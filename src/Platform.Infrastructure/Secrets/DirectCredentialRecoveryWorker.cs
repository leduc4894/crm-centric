using Microsoft.Extensions.Logging;

namespace Platform.Infrastructure.Secrets;

public sealed record DirectCredentialRecoveryCycle(int Recovered, int RecoveryRetryRequired, int CleanupAttempted, int CleanupRetryRequired, string Reason, Guid CorrelationId);

// Hosts supply the authorized tenant list and scoped worker/cleanup identities; every cycle starts at the beginning.
public sealed class DirectCredentialRecoveryWorker(DirectCredentialProvisioner provisioner, DirectCredentialCleanup cleanup, ILogger<DirectCredentialRecoveryWorker> logger)
{
    public async Task<DirectCredentialRecoveryCycle> RunTenantAsync(Guid tenant, CancellationToken ct)
    {
        var recovered = 0; var recoveryRetry = 0; var cleanupAttempted = 0; var cleanupRetry = 0;
        DirectCleanupCursor? cursor = null;
        do
        {
            var page = await provisioner.ReconcilePageAsync(tenant, cursor, 100, ct);
            recovered += page.Published; recoveryRetry += page.RetryRequired; cursor = page.Next;
        } while (cursor is not null);
        cursor = null;
        do
        {
            var page = await cleanup.SweepPageAsync(tenant, cursor, 100, ct);
            cleanupAttempted += page.Processed; cleanupRetry += page.RetryRequired; cursor = page.Next;
        } while (cursor is not null);
        var reason = recoveryRetry + cleanupRetry == 0 ? "OK" : "DIRECT_CREDENTIAL_RECOVERY_RETRY_REQUIRED";
        var correlation = Guid.NewGuid();
        if (reason != "OK") logger.LogWarning("Direct credential recovery needs retry {Reason} {CorrelationId}", reason, correlation);
        return new(recovered, recoveryRetry, cleanupAttempted, cleanupRetry, reason, correlation);
    }

    public async Task RunAsync(Func<CancellationToken, Task<IReadOnlyList<Guid>>> tenants, TimeSpan interval, CancellationToken ct)
    {
        if (interval < TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(interval));
        using var timer = new PeriodicTimer(interval);
        do
        {
            IReadOnlyList<Guid>? batch = null;
            try { batch = await tenants(ct) ?? throw new InvalidOperationException(); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            { logger.LogWarning("Direct credential recovery tenant list failed {Reason} {CorrelationId}", "DIRECT_CREDENTIAL_TENANT_LIST_UNAVAILABLE", Guid.NewGuid()); }
            if (batch is not null)
            {
                try
                {
                    foreach (var tenant in batch)
                    {
                        ct.ThrowIfCancellationRequested();
                        try { await RunTenantAsync(tenant, ct); }
                        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                        { logger.LogWarning("Direct credential recovery tenant failed {Reason} {CorrelationId}", "DIRECT_CREDENTIAL_TENANT_RECOVERY_UNAVAILABLE", Guid.NewGuid()); }
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                { logger.LogWarning("Direct credential recovery tenant list failed {Reason} {CorrelationId}", "DIRECT_CREDENTIAL_TENANT_LIST_UNAVAILABLE", Guid.NewGuid()); }
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }
    public async Task RunStreamAsync(Func<CancellationToken, IAsyncEnumerable<Guid>> tenants, TimeSpan interval, CancellationToken ct, Func<IDisposable?>? acquire = null)
    {
        if (interval < TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(interval));
        using var timer = new PeriodicTimer(interval);
        do
        {
            {
                using var lease = acquire?.Invoke();
                if (acquire is not null && lease is null) continue;
                try
                {
                    await foreach (var tenant in tenants(ct).WithCancellation(ct))
                    {
                        ct.ThrowIfCancellationRequested();
                        try { await RunTenantAsync(tenant,ct); }
                        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                        { logger.LogWarning("Direct credential recovery tenant failed {Reason} {CorrelationId}", "DIRECT_CREDENTIAL_TENANT_RECOVERY_UNAVAILABLE", Guid.NewGuid()); }
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                { logger.LogWarning("Direct credential recovery tenant list failed {Reason} {CorrelationId}", "DIRECT_CREDENTIAL_TENANT_LIST_UNAVAILABLE", Guid.NewGuid()); }
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

}
