using System.Diagnostics;

namespace Platform.Infrastructure.Integration;

// Privileged recovery composition. The restore callback and its credentials
// must be isolated from the gate. It never reopens the barrier or proves that
// changes since the backup have been reconciled.
internal static class IntegrationRecoveryController
{
    private static readonly TimeSpan Grace=TimeSpan.FromSeconds(6);
    internal static async Task<bool> RestoreAsync(VaultKv2SecretStore controller,Guid epoch,long version,Func<CancellationToken,Task> restore,CancellationToken ct)
    {
        if (controller is null || restore is null || epoch==Guid.Empty || version<1 || version==long.MaxValue) return false;
        if (!await controller.BlockRecoveryBarrierAsync(epoch,version,ct)) return false;
        var started=Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started)<Grace)
        {
            var remaining=Grace-Stopwatch.GetElapsedTime(started);
            if (remaining>TimeSpan.Zero) await Task.Delay(remaining,ct);
        }
        if (!await controller.RecoveryBarrierIsBlockedAsync(epoch,version+1,ct)) return false;
        await restore(ct);
        if (!await controller.RecoveryBarrierIsBlockedAsync(epoch,version+1,ct)) throw new VaultSecretException("VAULT_RECOVERY_UNKNOWN",Guid.NewGuid());
        return true;
    }
}
