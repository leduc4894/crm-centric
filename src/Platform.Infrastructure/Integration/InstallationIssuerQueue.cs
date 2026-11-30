using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record IssuerPreparationClaim(Guid WorkId,long ClaimToken,Guid InstallationId,string ActorIssuer,string ActorSubject,Guid CorrelationId);

// Queue operations only. The caller must validate the dedicated role and
// protected profile, keep the lease alive and execute preparation separately.
internal static class InstallationIssuerQueue
{
    internal static async Task<bool> ReleaseAsync(NpgsqlConnection connection,Guid tenant,IssuerPreparationClaim claim,CancellationToken ct)
    {
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await using var command=new NpgsqlCommand("SELECT platform.release_issuer_preparation(@tenant,@work,@token)",connection,transaction);
        command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("work",claim.WorkId); command.Parameters.AddWithValue("token",claim.ClaimToken);
        if (await command.ExecuteScalarAsync(ct) is not true) return false;
        try { await transaction.CommitAsync(ct); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",claim.CorrelationId,error); }
        return true;
    }

    internal static async Task<IssuerPreparationClaim?> ClaimAsync(NpgsqlConnection connection,Guid tenant,CancellationToken ct)
    {
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        IssuerPreparationClaim? claim;
        await using (var command=new NpgsqlCommand("SELECT * FROM platform.claim_issuer_preparation(@tenant)",connection,transaction))
        {
            command.Parameters.AddWithValue("tenant",tenant);
            await using var rows=await command.ExecuteReaderAsync(ct);
            claim=await rows.ReadAsync(ct) ? new(rows.GetGuid(0),rows.GetInt64(1),rows.GetGuid(2),rows.GetString(3),rows.GetString(4),rows.GetGuid(5)) : null;
        }
        if (claim is null) return null;
        try { await transaction.CommitAsync(ct); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",claim.CorrelationId,error); }
        return claim;
    }

    internal static async Task<bool> CompleteAsync(NpgsqlConnection connection,Guid tenant,IssuerPreparationClaim claim,CancellationToken ct)
    {
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,claim.InstallationId,claim.ActorIssuer,claim.ActorSubject,ct,issuerWorker:true);
        if (proof is null) return false;
        var credential=await InstallationCredentialIntentStore.ReadAsync(connection,transaction,tenant,claim.InstallationId,claim.WorkId,claim.ClaimToken,claim.ActorIssuer,claim.ActorSubject,ct);
        if (credential is null || credential.State!="stored" || credential.VaultVersion!=1 || credential.ApprovalRevision!=proof.ApprovalRevision ||
            credential.Fingerprint!=InstallationCredentialIntentStore.Fingerprint(tenant,claim.InstallationId,claim.ActorIssuer,claim.ActorSubject,proof)) return false;
        string[] audiences;
        try { audiences=InstallationIssuerAudiences.Select(proof.Proof.Manifest,proof.GrantedScopes,proof.ApprovedOrigins,proof.Proof.AllowedOrigins); }
        catch (InvalidOperationException) { return false; }
        await using var command=new NpgsqlCommand("SELECT platform.finish_issuer_preparation(@tenant,@installation,@work,@token,@issuer,@subject,@audiences)",connection,transaction);
        command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("installation",claim.InstallationId); command.Parameters.AddWithValue("work",claim.WorkId);
        command.Parameters.AddWithValue("token",claim.ClaimToken); command.Parameters.AddWithValue("issuer",claim.ActorIssuer); command.Parameters.AddWithValue("subject",claim.ActorSubject);
        command.Parameters.AddWithValue("audiences",audiences);
        if (await command.ExecuteScalarAsync(ct) is not true) return false;
        try { await transaction.CommitAsync(ct); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",claim.CorrelationId,error); }
        return true;
    }
}
