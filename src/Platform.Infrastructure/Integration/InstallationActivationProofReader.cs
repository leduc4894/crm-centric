using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record VerifiedInstallationActivationProof(VerifiedInstallationApprovalProof Proof,long ApprovalRevision,string[] GrantedScopes,string[] ApprovedOrigins);

// Internal evidence only; neither this verifier nor its SQL reads issue a
// credential, validate a challenge or authorize an active installation.
internal static class InstallationActivationProofReader
{
    internal static async Task<VerifiedInstallationActivationProof?> ReadAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        Guid tenant,Guid installation,string issuer,string subject,CancellationToken ct,bool issuerWorker=false)
    {
        if (transaction.Connection!=connection || transaction.IsolationLevel!=IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        var proof=await InstallationApprovalProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct,activation:true,issuerWorker:issuerWorker);
        if (proof is null) return null;
        long approvalRevision; string hash; string[] schemaHashes,scopes,origins;
        await using (var command=new NpgsqlCommand("SELECT * FROM platform.get_installation_activation_approval(@tenant,@installation,@issuer,@subject)",connection,transaction))
        {
            command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("installation",installation);
            command.Parameters.AddWithValue("issuer",issuer); command.Parameters.AddWithValue("subject",subject);
            await using var reader=await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            approvalRevision=reader.GetInt64(0); hash=reader.GetString(1); schemaHashes=reader.GetFieldValue<string[]>(2);
            scopes=reader.GetFieldValue<string[]>(3); origins=reader.GetFieldValue<string[]>(4);
        }
        var projection=InstallationManifestProjection.Create(proof.Manifest);
        var hashes=schemaHashes.ToHashSet(StringComparer.Ordinal); var scopeSet=scopes.ToHashSet(StringComparer.Ordinal); var originSet=origins.ToHashSet(StringComparer.Ordinal);
        if (approvalRevision<=0 || hash!=projection.ManifestHash || hashes.Count!=schemaHashes.Length || scopeSet.Count!=scopes.Length || originSet.Count!=origins.Length ||
            !hashes.SetEquals(proof.Schemas.Select(s => s.Reference.Sha256)) || !scopeSet.IsSubsetOf(projection.RequestedScopes) ||
            !originSet.IsSubsetOf(projection.RequestedOrigins) || !originSet.IsSubsetOf(proof.AllowedOrigins) || !projection.CrossOriginSchemaOrigins.All(originSet.Contains))
            throw new InvalidDataException("INSTALL_APPROVAL_MISMATCH");
        return new(proof,approvalRevision,scopes,origins);
    }
}
