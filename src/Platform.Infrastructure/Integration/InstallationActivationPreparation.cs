using Npgsql;
using Platform.Infrastructure.Persistence;
using System.Data;

namespace Platform.Infrastructure.Integration;

// Claimed-work composition only. A separately isolated worker must validate its
// database role, profile, lease heartbeat, issuer authorization and recovery
// controls. This never delivers a secret or enables an installation/client.
internal static class InstallationActivationPreparation
{
    internal static async Task<IssuerProvisionOutcome> RunAuthorizedAsync(NpgsqlConnection connection,string workerRole,string applicationRole,Guid tenant,Guid installation,Guid work,long token,string issuer,string subject,
        string adminOrigin,string realm,string gateAudience,Guid correlation,VaultKv2SecretStore vault,KeycloakClientProvision keycloak,string adminToken,CancellationToken ct)
    {
        await DatabaseRoleGrants.ValidateInstallationIssuerRuntimeSelfAsync(connection,workerRole,applicationRole,ct);
        return await RunAsync(connection,tenant,installation,work,token,issuer,subject,adminOrigin,realm,gateAudience,correlation,vault,keycloak,adminToken,ct,issuerWorker:true);
    }

    internal static async Task<IssuerProvisionOutcome> RunAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,string issuer,string subject,
        string adminOrigin,string realm,string gateAudience,Guid correlation,VaultKv2SecretStore vault,KeycloakClientProvision keycloak,string adminToken,CancellationToken ct,bool issuerWorker=false)
    {
        var challenge=await InstallationCredentialProvisioner.ProvisionAsync(connection,tenant,installation,work,token,issuer,subject,correlation,vault,ct,issuerWorker);
        if (challenge.Result!=CredentialProvisionResult.Stored)
            return challenge.Result==CredentialProvisionResult.GuardRejected
                ? new(IssuerProvisionResult.GuardRejected,challenge.Reason,challenge.CorrelationId)
                : new(IssuerProvisionResult.RemediationRequired,challenge.Reason,challenge.CorrelationId);
        string[] audiences;
        await using (var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
        {
            var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct,issuerWorker);
            var current=proof is null ? null : await InstallationCredentialIntentStore.ReadAsync(connection,transaction,tenant,installation,work,token,issuer,subject,ct);
            if (proof is null || current is null || current.State!="stored" || current.VaultVersion!=1 || current.ApprovalRevision!=proof.ApprovalRevision ||
                current.Fingerprint!=InstallationCredentialIntentStore.Fingerprint(tenant,installation,issuer,subject,proof))
                return new(IssuerProvisionResult.GuardRejected,"INSTALL_GUARD_REJECTED",correlation);
            try { audiences=InstallationIssuerAudiences.Select(proof.Proof.Manifest,proof.GrantedScopes,proof.ApprovedOrigins,proof.Proof.AllowedOrigins); }
            catch (InvalidOperationException) { return new(IssuerProvisionResult.GuardRejected,"INSTALL_EGRESS_DENIED",correlation); }
            await transaction.CommitAsync(ct);
        }
        if (audiences.Length==0) return new(IssuerProvisionResult.NotRequired,"INSTALL_ISSUER_NOT_REQUIRED",correlation);
        foreach (var audience in audiences)
        {
            var intent=await InstallationIssuerIntentStore.PrepareAsync(connection,tenant,installation,work,token,issuer,subject,
                adminOrigin,realm,gateAudience,correlation,ct,audience,issuerWorker);
            if (intent is null) return new(IssuerProvisionResult.GuardRejected,"INSTALL_GUARD_REJECTED",correlation);
            var result=await InstallationIssuerProvisioner.ProvisionAsync(connection,tenant,installation,work,token,issuer,subject,intent,vault,keycloak,adminToken,ct,issuerWorker);
            if (result.Result!=IssuerProvisionResult.Disabled) return result;
        }
        return new(IssuerProvisionResult.Disabled,"INSTALL_ISSUER_DISABLED",correlation);
    }
}
