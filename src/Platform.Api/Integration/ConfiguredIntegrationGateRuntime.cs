using System.Security.Cryptography.X509Certificates;

namespace Platform.Api.Integration;

// Reload protected operator state per check, retain it until after the
// committed decision and reject if any input changes while it is in use.
internal sealed class ConfiguredIntegrationGateRuntime(string profilePath) : IIntegrationGateRuntime
{
    public async Task<IntegrationAuthorizationDecisionResult?> CheckAsync(X509Certificate2 peer,AuthorizationGateInput input,Guid correlation,CancellationToken ct)
    {
        using var profile=IntegrationGateProfile.Load(profilePath);
        using var runtime=profile.CreateRuntime();
        return await runtime.CheckAsync(peer,input,correlation,ct);
    }
    public override string ToString() => nameof(ConfiguredIntegrationGateRuntime);
}
