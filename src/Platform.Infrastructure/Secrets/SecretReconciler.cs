namespace Platform.Infrastructure.Secrets;

public sealed class SecretReconciler(SecretProvisioner provisioner)
{
    // A caller with verified management authority can reconcile without resubmitting credential material.
    public Task<ProvisionResult> ReconcileAsync(string issuer, string subject, Guid tenant, Guid installation,
        SecretDirection direction, Guid operationId, CancellationToken ct) =>
        provisioner.RunAsync(issuer, subject, tenant, installation, direction, operationId, null, ct);
}
