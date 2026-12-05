using Microsoft.Extensions.Diagnostics.HealthChecks;
using Platform.Infrastructure.Secrets;

namespace Platform.Api.Operations;

// Workload composition supplies the scoped store and its dedicated non-secret probe binding.
public sealed record OpenBaoReadinessBinding(ISecretStore Store, SecretReference Probe);

public sealed class OpenBaoIntegrationReadiness(OpenBaoReadinessBinding? binding = null) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        if (binding is null)
            return HealthCheckResult.Unhealthy("OPENBAO_REISSUE_REQUIRED",
                data: new Dictionary<string, object> { ["correlationId"] = Guid.NewGuid() });

        var read = await binding.Store.ReadAsync(binding.Probe, cancellationToken);
        var data = new Dictionary<string, object> { ["correlationId"] = read.CorrelationId };
        return read.Status == SecretStatus.Success
            ? HealthCheckResult.Healthy(data: data)
            : HealthCheckResult.Unhealthy(read.Reason, data: data);
    }
}
