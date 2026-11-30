using Npgsql;
using Platform.Infrastructure.Persistence;

namespace Platform.Infrastructure.Integration;

// One tenant batch. The hosting process must supply an independently
// protected, refreshable profile and run bounded tenant discovery.
internal static class InstallationIssuerWorker
{
    internal static async Task<bool> ProcessTenantAsync(NpgsqlDataSource source,string role,string applicationRole,Guid tenant,string adminOrigin,string realm,string gateAudience,
        VaultKv2SecretStore vault,KeycloakClientProvision keycloak,string adminToken,Func<bool> profileFresh,CancellationToken ct,TimeSpan? heartbeatInterval=null)
    {
        if (heartbeatInterval is { } interval && interval<=TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(heartbeatInterval));
        if (profileFresh is null || !profileFresh()) throw new BootstrapProcessingException("INSTALL_ISSUER_CONFIGURATION_INVALID",Guid.NewGuid(),new InvalidOperationException());
        await using var connection=await source.OpenConnectionAsync(ct);
        await DatabaseRoleGrants.ValidateInstallationIssuerRuntimeSelfAsync(connection,role,applicationRole,ct);
        var claim=await InstallationIssuerQueue.ClaimAsync(connection,tenant,ct);
        if (claim is null) return false;
        using var heartbeatStop=new CancellationTokenSource();
        using var workStop=CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var heartbeatCancellation=CancellationTokenSource.CreateLinkedTokenSource(ct,heartbeatStop.Token);
        var heartbeat=HeartbeatAsync();
        try
        {
            var outcome=await InstallationActivationPreparation.RunAuthorizedAsync(connection,role,applicationRole,tenant,claim.InstallationId,claim.WorkId,claim.ClaimToken,
                claim.ActorIssuer,claim.ActorSubject,adminOrigin,realm,gateAudience,claim.CorrelationId,vault,keycloak,adminToken,workStop.Token);
            heartbeatStop.Cancel(); await heartbeat;
            if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
            if (workStop.IsCancellationRequested) throw new BootstrapProcessingException("INSTALL_LEASE_LOST",claim.CorrelationId,new InvalidOperationException());
            if (!profileFresh() || outcome.Result is not (IssuerProvisionResult.Disabled or IssuerProvisionResult.NotRequired))
            {
                if (!await InstallationIssuerQueue.ReleaseAsync(connection,tenant,claim,ct)) throw new BootstrapProcessingException("INSTALL_LEASE_LOST",claim.CorrelationId,new InvalidOperationException());
                throw new BootstrapProcessingException(profileFresh() ? outcome.Reason : "INSTALL_ISSUER_CONFIGURATION_INVALID",claim.CorrelationId,new InvalidOperationException());
            }
            await DatabaseRoleGrants.ValidateInstallationIssuerRuntimeSelfAsync(connection,role,applicationRole,ct);
            if (!profileFresh() || !await InstallationIssuerQueue.CompleteAsync(connection,tenant,claim,ct))
                throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",claim.CorrelationId,new InvalidOperationException());
            return true;
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        { throw new BootstrapProcessingException("INSTALL_LEASE_LOST",claim.CorrelationId,error); }
        finally { heartbeatStop.Cancel(); await heartbeat; }

        async Task HeartbeatAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(heartbeatInterval ?? TimeSpan.FromSeconds(15),heartbeatCancellation.Token);
                    await using var ping=await source.OpenConnectionAsync(heartbeatCancellation.Token);
                    await DatabaseRoleGrants.ValidateInstallationIssuerRuntimeSelfAsync(ping,role,applicationRole,heartbeatCancellation.Token);
                    await using var command=new NpgsqlCommand("SELECT platform.heartbeat_installation_activation_work(@tenant,@work,@token)",ping);
                    command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("work",claim.WorkId); command.Parameters.AddWithValue("token",claim.ClaimToken);
                    if (await command.ExecuteScalarAsync(heartbeatCancellation.Token) is not true) { workStop.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) when (heartbeatCancellation.IsCancellationRequested) { }
            catch (Exception error) when (error is NpgsqlException or InvalidOperationException or TimeoutException)
            { workStop.Cancel(); }
        }
    }
}
