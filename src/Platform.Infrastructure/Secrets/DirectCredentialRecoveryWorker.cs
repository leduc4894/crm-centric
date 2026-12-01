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
            foreach (var tenant in await tenants(ct)) await RunTenantAsync(tenant, ct);
        } while (await timer.WaitForNextTickAsync(ct));
    }
}
