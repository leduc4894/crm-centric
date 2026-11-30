using Npgsql;

namespace Platform.Infrastructure.Integration;

// Claimed-work composition only. A separately isolated worker must validate its
// database role, profile, lease heartbeat, issuer authorization and recovery
// controls. This never delivers a secret or enables an installation/client.
internal static class InstallationActivationPreparation
{
    internal static async Task<IssuerProvisionOutcome> RunAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,string issuer,string subject,
        string adminOrigin,string realm,string gateAudience,Guid correlation,VaultKv2SecretStore vault,KeycloakClientProvision keycloak,string adminToken,CancellationToken ct)
    {
        var challenge=await InstallationCredentialProvisioner.ProvisionAsync(connection,tenant,installation,work,token,issuer,subject,correlation,vault,ct);
        if (challenge.Result!=CredentialProvisionResult.Stored)
            return challenge.Result==CredentialProvisionResult.GuardRejected
                ? new(IssuerProvisionResult.GuardRejected,challenge.Reason,challenge.CorrelationId)
                : new(IssuerProvisionResult.RemediationRequired,challenge.Reason,challenge.CorrelationId);
        var intent=await InstallationIssuerIntentStore.PrepareAsync(connection,tenant,installation,work,token,issuer,subject,
            adminOrigin,realm,gateAudience,correlation,ct);
        if (intent is null) return new(IssuerProvisionResult.GuardRejected,"INSTALL_GUARD_REJECTED",correlation);
        return await InstallationIssuerProvisioner.ProvisionAsync(connection,tenant,installation,work,token,issuer,subject,intent,vault,keycloak,adminToken,ct);
    }
}
