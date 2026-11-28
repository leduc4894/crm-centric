using Microsoft.Extensions.Logging;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Internal composition only. Callers must supply a trusted source lookup and
// isolated credentials; no hosted worker, DI registration or production grant.
internal static class InstallationWorkerCycle
{
    internal static Task<Guid?> RunPageAsync(NpgsqlDataSource source, Guid? cursor, int limit,
        BootstrapCapabilityClient capability, SafeFetchClient fetch,
        Func<Guid, Guid, long, CancellationToken, Task<string>> lookup, ILogger logger, CancellationToken ct,
        TimeSpan? heartbeatInterval = null, Action? afterCommit = null) =>
        InstallationWorkerScan.ScanAsync(source, cursor, limit, async (tenant, work, token, correlation, tokenCt) =>
        {
            await InstallationLeaseHeartbeat.RunAsync(source, tenant, work, token, correlation,
                heartbeatInterval ?? TimeSpan.FromSeconds(20), async leaseCt =>
                {
                    var manifestUrl = await lookup(tenant, work, token, leaseCt);
                    await using var connection = await source.OpenConnectionAsync(leaseCt);
                    await InstallationBootstrapProcessor.ProcessAsync(connection, capability, fetch, tenant, work, token, manifestUrl, correlation, leaseCt, afterCommit);
                }, tokenCt);
        }, logger, ct);
}
