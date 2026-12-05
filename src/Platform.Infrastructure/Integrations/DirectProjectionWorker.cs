using Microsoft.Extensions.Logging;
using Npgsql;
using Platform.Infrastructure.Secrets;

namespace Platform.Infrastructure.Integrations;

// Tenant IDs come from the database's restricted tenant enumeration, never from the event.
internal sealed class DirectProjectionWorker(NpgsqlDataSource database,
    Func<Guid, Guid, Guid, string, CancellationToken, Task<DirectInboxTransitResult>> decrypt,
    ILogger<DirectProjectionWorker> logger)
{
    private readonly string workerId = Guid.NewGuid().ToString("N");

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        var projection = new DirectTimelineProjection(database, decrypt);
        await foreach (var tenant in new DirectCredentialTenantSource(database).EnumerateAsync(ct))
        {
            try
            {
                var lease = await projection.ClaimAsync(tenant, workerId, TimeSpan.FromSeconds(60), ct);
                if (lease is null) continue;
                var result = await projection.PrepareAsync(tenant, lease, ct);
                if (result.Reason is "EVENT_REVIEW_UNAVAILABLE" or "EVENT_REVIEW_LEASE_INVALID")
                    logger.LogWarning("Projection retry required {Reason} {CorrelationId}", result.Reason, result.CorrelationId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            { logger.LogWarning("Projection retry required {Reason} {CorrelationId}", "EVENT_REVIEW_UNAVAILABLE", Guid.NewGuid()); }
        }
    }
}
