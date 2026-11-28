using Microsoft.Extensions.Logging;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Internal composition only. Isolated credentials remain required; no hosted
// worker, DI registration or production grant is configured.
internal static class InstallationWorkerCycle
{
    internal static Task<Guid?> RunPageAsync(NpgsqlDataSource source, Guid? cursor, int limit,
        BootstrapCapabilityClient capability, SafeFetchClient fetch, ILogger logger, CancellationToken ct,
        TimeSpan? heartbeatInterval = null, Action? afterCommit = null) =>
        InstallationWorkerScan.ScanAsync(source, cursor, limit, async (tenant, work, token, correlation, tokenCt) =>
        {
            await InstallationLeaseHeartbeat.RunAsync(source, tenant, work, token, correlation,
                heartbeatInterval ?? TimeSpan.FromSeconds(20), async leaseCt =>
                {
                    await using var connection = await source.OpenConnectionAsync(leaseCt);
                    string manifestUrl; Guid originalCorrelation;
                    await using (var command = new NpgsqlCommand("SELECT manifest_url,correlation_id FROM platform.get_installation_work_source(@tenant,@work,@token)", connection))
                    {
                        command.Parameters.AddWithValue("tenant", tenant); command.Parameters.AddWithValue("work", work); command.Parameters.AddWithValue("token", token);
                        await using var reader = await command.ExecuteReaderAsync(leaseCt);
                        if (!await reader.ReadAsync(leaseCt)) throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED", correlation, new InvalidOperationException("source unavailable"));
                        manifestUrl = reader.GetString(0); originalCorrelation = reader.GetGuid(1);
                    }
                    await InstallationBootstrapProcessor.ProcessAsync(connection, capability, fetch, tenant, work, token, manifestUrl, originalCorrelation, leaseCt, afterCommit);
                }, tokenCt);
        }, logger, ct);
}
