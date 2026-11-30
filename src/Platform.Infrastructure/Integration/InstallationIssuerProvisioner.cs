using System.Security.Cryptography;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal enum IssuerProvisionResult { Disabled,NotRequired,GuardRejected,RemediationRequired }
internal sealed record IssuerProvisionOutcome(IssuerProvisionResult Result,string Reason,Guid CorrelationId);

// Unregistered orchestration. An outcome records that a client was observed
// disabled at provisioning time; it does not authorize delivery or activation.
// Unknown client creation is never retried blindly and needs reconciliation.
internal static class InstallationIssuerProvisioner
{
    internal static async Task<IssuerProvisionOutcome> ProvisionAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,
        string issuer,string subject,IssuerProvisionIntent expected,VaultKv2SecretStore vault,KeycloakClientProvision keycloak,string adminToken,CancellationToken ct,bool issuerWorker=false,IssuerAuthorityPeer? authority=null)
    {
        var correlation=expected.CorrelationId;
        IssuerProvisionOutcome Guard() => new(IssuerProvisionResult.GuardRejected,"INSTALL_GUARD_REJECTED",correlation);
        IssuerProvisionOutcome Remediate() => new(IssuerProvisionResult.RemediationRequired,"INSTALL_ISSUER_REMEDIATION",correlation);
        if (!keycloak.MatchesOrigin(expected.AdminOrigin)) return Guard();
        Task<IssuerProvisionIntent?> ReadIntent(string? pin) => InstallationIssuerIntentStore.PrepareAsync(connection,tenant,installation,work,token,issuer,subject,
            expected.AdminOrigin,expected.Realm,expected.GateAudience,correlation,ct,expected.Audience,issuerWorker,authority,pin);
        var intent=await ReadIntent(null);
        if (intent is null || intent.OperationId!=expected.OperationId || intent.GenerationId!=expected.GenerationId ||
            intent.Fingerprint!=expected.Fingerprint || intent.ChallengeOperationId!=expected.ChallengeOperationId) return Guard();
        string pin;
        try { pin=await vault.ReadProviderPinAsync(ct); }
        catch (VaultSecretException) { return Remediate(); }
        if (intent.State!="prepared" && await ReadIntent(pin) is null) return Remediate();
        var binding=new VaultSecretBinding(intent.OperationId,intent.GenerationId,"issuer-client",intent.Fingerprint);
        byte[]? generated=null;
        try
        {
            if (intent.State=="client_disabled")
            {
                using var existing=await vault.ReadExactAsync(binding,1,ct);
                return await keycloak.ReconcileDisabledAsync(adminToken,intent.Realm,installation,intent.GenerationId,intent.OperationId,intent.Audience,intent.GateAudience,intent.Scopes,existing.Bytes,correlation,ct)
                    ? new(IssuerProvisionResult.Disabled,"INSTALL_ISSUER_DISABLED",correlation) : Remediate();
            }
            if (intent.State=="prepared")
            {
                if (!await InstallationIssuerIntentStore.AdvanceAsync(connection,tenant,installation,work,token,issuer,subject,intent,"prepared","secret_writing",ct,issuerWorker,authority,pin)) return Guard();
                if (pin!=await vault.ReadProviderPinAsync(ct)) return Remediate();
                generated=RandomNumberGenerator.GetBytes(32);
                try { _=await vault.CreateAsync(binding,generated,ct); }
                catch (VaultSecretException) { /* Inspect the exact version once; never regenerate on an uncertain write. */ }
                intent=intent with { State="secret_writing" };
            }
            if (intent.State=="secret_writing")
            {
                try
                {
                    using var stored=await vault.ReadExactAsync(binding,1,ct);
                    if (generated is not null && !CryptographicOperations.FixedTimeEquals(generated,stored.Bytes.Span)) return Remediate();
                }
                catch (VaultSecretException) { return Remediate(); }
                if (pin!=await vault.ReadProviderPinAsync(ct)) return Remediate();
                if (!await InstallationIssuerIntentStore.AdvanceAsync(connection,tenant,installation,work,token,issuer,subject,intent,"secret_writing","secret_stored",ct,issuerWorker,authority,pin)) return Guard();
                intent=intent with { State="secret_stored" };
            }
            if (intent.State=="client_creating")
            {
                using var existing=await vault.ReadExactAsync(binding,1,ct);
                if (!await keycloak.ReconcileDisabledAsync(adminToken,intent.Realm,installation,intent.GenerationId,intent.OperationId,intent.Audience,intent.GateAudience,intent.Scopes,existing.Bytes,correlation,ct)) return Remediate();
                if (!await InstallationIssuerIntentStore.AdvanceAsync(connection,tenant,installation,work,token,issuer,subject,intent,"client_creating","client_disabled",ct,issuerWorker,authority,pin)) return Guard();
                return new(IssuerProvisionResult.Disabled,"INSTALL_ISSUER_DISABLED",correlation);
            }
            if (intent.State!="secret_stored") return Guard();
            using var secret=await vault.ReadExactAsync(binding,1,ct);
            if (!await InstallationIssuerIntentStore.AdvanceAsync(connection,tenant,installation,work,token,issuer,subject,intent,"secret_stored","client_creating",ct,issuerWorker,authority,pin)) return Guard();
            DisabledIssuerClient? disabled;
            try { disabled=await keycloak.CreateDisabledAsync(adminToken,intent.Realm,installation,intent.GenerationId,intent.OperationId,intent.Audience,intent.GateAudience,intent.Scopes,secret.Bytes,correlation,ct); }
            catch (KeycloakClientProvisionException) { return Remediate(); }
            if (disabled is null || disabled.ClientUuid!=intent.OperationId) return Remediate();
            if (!await keycloak.ReconcileDisabledAsync(adminToken,intent.Realm,installation,intent.GenerationId,intent.OperationId,intent.Audience,intent.GateAudience,intent.Scopes,secret.Bytes,correlation,ct)) return Remediate();
            if (!await InstallationIssuerIntentStore.AdvanceAsync(connection,tenant,installation,work,token,issuer,subject,intent,"client_creating","client_disabled",ct,issuerWorker,authority,pin)) return Guard();
            return new(IssuerProvisionResult.Disabled,"INSTALL_ISSUER_DISABLED",correlation);
        }
        catch (PostgresException error) when (error.SqlState==PostgresErrorCodes.CheckViolation && error.ConstraintName=="issuer_generation_vault_pin")
        { return new(IssuerProvisionResult.RemediationRequired,"INSTALL_ISSUER_VAULT_GENERATION_REMEDIATION",correlation); }
        catch (VaultSecretException) { return Remediate(); }
        finally { if (generated is not null) CryptographicOperations.ZeroMemory(generated); }
    }
}
