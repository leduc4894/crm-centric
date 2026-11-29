using System.Text.Json;

namespace Platform.Infrastructure.Integration;

// Target selection only. Callers must revalidate current approval/trust and
// obtain an origin-bound permit before any connection is attempted.
internal static class InstallationActivationTarget
{
    internal static Uri Challenge(ValidatedManifest manifest)
    {
        var origin=InstallationManifestProjection.Origin(manifest.BaseUrl);
        return new Uri(origin+"/.well-known/crm-installation-challenge",new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization=true });
    }

    internal static Uri Health(ValidatedManifest manifest)
    {
        if (!manifest.Document.TryGetProperty("capabilities",out var capabilities) || capabilities.ValueKind!=JsonValueKind.Array ||
            !capabilities.EnumerateArray().Any(item => item.ValueKind==JsonValueKind.String && item.GetString()=="health") ||
            !manifest.Document.TryGetProperty("healthUrl",out var value) || value.ValueKind!=JsonValueKind.String || value.GetString() is not { Length:>0 } raw ||
            !Uri.TryCreate(raw,new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization=true },out var target))
            throw new InvalidOperationException("INSTALL_HEALTH_UNAVAILABLE");
        _=InstallationManifestProjection.Origin(target);
        return target;
    }
}
