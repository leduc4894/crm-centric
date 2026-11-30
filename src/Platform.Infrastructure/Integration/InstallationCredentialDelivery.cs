using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record InstallationDeliveryResult(bool Confirmed,string Reason,Guid CorrelationId);

// Unregistered operator transport. Only DeliverAsync verifies remote possession.
internal static class InstallationCredentialDelivery
{
    internal static async Task<InstallationDeliveryResult> DeliverAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,
        string issuer,string subject,VaultKv2SecretStore store,InstallationSshRecipient recipient,Guid correlation,CancellationToken ct)
    {
        if (correlation==Guid.Empty) throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",Guid.NewGuid(),new ArgumentException());
        var rejected=new InstallationDeliveryResult(false,"INSTALL_GUARD_REJECTED",correlation);
        try
        {
            var pin=await store.ReadProviderPinAsync(ct);
            CredentialIntent? current;
            await using (var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
            {
                await InstallationCredentialIntentStore.SetProviderPinAsync(connection,transaction,"challenge",pin,ct);
                var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct);
                if (proof is null) return rejected;
                var challenge=InstallationActivationTarget.SelectAuthorized(proof.Proof.Manifest,"challenge",proof.ApprovedOrigins,proof.Proof.AllowedOrigins);
                if (!string.Equals(challenge.AbsoluteUri,recipient.Challenge.AbsoluteUri,StringComparison.Ordinal)) return rejected;
                current=await InstallationCredentialIntentStore.ReadAsync(connection,transaction,tenant,installation,work,token,issuer,subject,ct);
                if (current is null || current.State!="stored" || current.VaultVersion!=1 || current.ApprovalRevision!=proof.ApprovalRevision ||
                    current.Fingerprint!=InstallationCredentialIntentStore.Fingerprint(tenant,installation,issuer,subject,proof)) return rejected;
                await transaction.CommitAsync(ct);
            }
            var descriptor=string.Join("\n","crm-demo-binding-v1",tenant.ToString("D"),installation.ToString("D"),
                current.GenerationId.ToString("D"),current.OperationId.ToString("D"),"1",current.Fingerprint,pin,recipient.Challenge.AbsoluteUri);
            var binding=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(descriptor)));
            using var key=await store.ReadExactAsync(new(current.OperationId,current.GenerationId,"challenge",current.Fingerprint),1,ct);
            if (await store.ReadProviderPinAsync(ct)!=pin) return rejected;
            await recipient.TransferAsync(binding,key,ct);
            if (await store.ReadProviderPinAsync(ct)!=pin) return rejected;
            var confirmed=await ConfirmAsync(connection,tenant,installation,work,token,issuer,subject,current.OperationId,current.GenerationId,
                1,correlation,ct,pin);
            return confirmed ? new(true,"INSTALL_CREDENTIAL_DELIVERED",correlation) : rejected;
        }
        catch (Exception ex) when (ex is not BootstrapProcessingException && !ct.IsCancellationRequested)
        {
            // SSH stderr, provider and local paths are intentionally excluded.
            throw new BootstrapProcessingException("INSTALL_DELIVERY_UNCONFIRMED",correlation,new IOException());
        }
    }

    // Existing internal attestation primitive for fixtures. Do not expose as an operator entry point.
    internal static async Task<bool> ConfirmAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,string issuer,string subject,
        Guid operation,Guid generation,long version,Guid correlation,CancellationToken ct,string? providerPin=null)
    {
        if (operation==Guid.Empty || generation==Guid.Empty || version!=1 || correlation==Guid.Empty) return false;
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await InstallationCredentialIntentStore.SetProviderPinAsync(connection,transaction,"challenge",providerPin,ct);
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
