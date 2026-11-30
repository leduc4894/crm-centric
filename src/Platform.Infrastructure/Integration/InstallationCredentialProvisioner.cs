using System.Security.Cryptography;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal enum CredentialProvisionResult { Stored,RemediationRequired,GuardRejected }
internal sealed record CredentialProvisionOutcome(CredentialProvisionResult Result,string Reason,Guid CorrelationId);

// Unregistered orchestration. It never delivers a key or activates a binding.
// Vault access occurs outside database transactions; a durable writing state
// prevents generation of a second key after an uncertain result or restart.
internal static class InstallationCredentialProvisioner
{
    internal static async Task<CredentialProvisionOutcome> ProvisionAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,
        string issuer,string subject,Guid correlation,VaultKv2SecretStore provider,CancellationToken ct,bool issuerWorker=false)
    {
        var intent=await InstallationCredentialIntentStore.PrepareAsync(connection,tenant,installation,work,token,issuer,subject,correlation,ct,issuerWorker);
        if (intent is null) return new(CredentialProvisionResult.GuardRejected,"INSTALL_GUARD_REJECTED",correlation);
        string pin;
        try { pin=await provider.ReadProviderPinAsync(ct); }
        catch (VaultSecretException) { return new(CredentialProvisionResult.RemediationRequired,"INSTALL_CREDENTIAL_REMEDIATION",intent.CorrelationId); }
        if (intent.State!="prepared" && await InstallationCredentialIntentStore.PrepareAsync(connection,tenant,installation,work,token,issuer,subject,correlation,ct,issuerWorker,pin) is null)
            return new(CredentialProvisionResult.RemediationRequired,"INSTALL_CREDENTIAL_REMEDIATION",intent.CorrelationId);
        var binding=new VaultSecretBinding(intent.OperationId,intent.GenerationId,"challenge",intent.Fingerprint);
        byte[]? generated=null;
        try
        {
            if (intent.State=="prepared")
            {
                if (!await InstallationCredentialIntentStore.BeginWriteAsync(connection,tenant,installation,work,token,issuer,subject,intent,ct,issuerWorker,pin))
                    return new(CredentialProvisionResult.RemediationRequired,"INSTALL_CREDENTIAL_REMEDIATION",intent.CorrelationId);
                if (pin!=await provider.ReadProviderPinAsync(ct)) return new(CredentialProvisionResult.RemediationRequired,"INSTALL_CREDENTIAL_REMEDIATION",intent.CorrelationId);
                generated=RandomNumberGenerator.GetBytes(32);
                try { _=await provider.CreateAsync(binding,generated,ct); }
                catch (VaultSecretException) { /* Reconcile the exact version; never repeat the write. */ }
            }
            else if (intent.State is not ("writing" or "stored"))
                return new(CredentialProvisionResult.GuardRejected,"INSTALL_GUARD_REJECTED",intent.CorrelationId);

            try
            {
                using var verified=await provider.ReadExactAsync(binding,1,ct);
                if (generated is not null && !CryptographicOperations.FixedTimeEquals(generated,verified.Bytes.Span))
                    return new(CredentialProvisionResult.RemediationRequired,"INSTALL_CREDENTIAL_REMEDIATION",intent.CorrelationId);
            }
            catch (VaultSecretException)
            {
                return new(CredentialProvisionResult.RemediationRequired,"INSTALL_CREDENTIAL_REMEDIATION",intent.CorrelationId);
            }
            if (pin!=await provider.ReadProviderPinAsync(ct)) return new(CredentialProvisionResult.RemediationRequired,"INSTALL_CREDENTIAL_REMEDIATION",intent.CorrelationId);
            if (!await InstallationCredentialIntentStore.MarkStoredAfterVerificationAsync(connection,tenant,installation,work,token,issuer,subject,intent,ct,issuerWorker,pin))
                return new(CredentialProvisionResult.GuardRejected,"INSTALL_GUARD_REJECTED",intent.CorrelationId);
            return new(CredentialProvisionResult.Stored,"INSTALL_CREDENTIAL_STORED",intent.CorrelationId);
        }
        catch (VaultSecretException) { return new(CredentialProvisionResult.RemediationRequired,"INSTALL_CREDENTIAL_REMEDIATION",intent.CorrelationId); }
        finally { if (generated is not null) CryptographicOperations.ZeroMemory(generated); }
    }
}
