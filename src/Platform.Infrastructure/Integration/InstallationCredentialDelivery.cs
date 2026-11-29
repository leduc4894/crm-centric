using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// This is a trusted operator attestation, not a delivery mechanism. Before
// calling, the operator must authenticate the signed recipient and transfer
// the exact Vault version out-of-band. This cannot prove receiver enforcement.
// It is internal, unregistered and ungranted until a trusted operator path exists.
internal static class InstallationCredentialDelivery
{
    internal static async Task<bool> ConfirmAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,string issuer,string subject,
        Guid operation,Guid generation,long version,Guid correlation,CancellationToken ct)
    {
        if (operation==Guid.Empty || generation==Guid.Empty || version!=1 || correlation==Guid.Empty) return false;
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct);
        if (proof is null) return false;
        var intent=await InstallationCredentialIntentStore.ReadAsync(connection,transaction,tenant,installation,work,token,issuer,subject,ct);
        if (intent is null || intent.OperationId!=operation || intent.GenerationId!=generation || intent.State!="stored" || intent.VaultVersion!=version ||
            intent.ApprovalRevision!=proof.ApprovalRevision || intent.Fingerprint!=InstallationCredentialIntentStore.Fingerprint(tenant,installation,issuer,subject,proof)) return false;
        var receiver=InstallationActivationTarget.SelectAuthorized(proof.Proof.Manifest,"challenge",proof.ApprovedOrigins,proof.Proof.AllowedOrigins);
        var origin=InstallationManifestProjection.Origin(receiver);
        await using (var command=new NpgsqlCommand("SELECT platform.confirm_installation_credential_delivery(@tenant,@installation,@work,@token,@issuer,@subject,@operation,@generation,@version,@origin,@correlation)",connection,transaction))
        {
            command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("installation",installation); command.Parameters.AddWithValue("work",work); command.Parameters.AddWithValue("token",token);
            command.Parameters.AddWithValue("issuer",issuer); command.Parameters.AddWithValue("subject",subject); command.Parameters.AddWithValue("operation",operation); command.Parameters.AddWithValue("generation",generation);
            command.Parameters.AddWithValue("version",version); command.Parameters.AddWithValue("origin",origin); command.Parameters.AddWithValue("correlation",correlation);
            if (await command.ExecuteScalarAsync(ct) is not true) return false;
        }
        try { await transaction.CommitAsync(ct); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",correlation,error); }
        return true;
    }
}
