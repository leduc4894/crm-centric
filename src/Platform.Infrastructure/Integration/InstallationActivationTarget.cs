using System.Text.Json;

namespace Platform.Infrastructure.Integration;

// Target selection only. Callers must revalidate current approval/trust and
// obtain an origin-bound permit before any connection is attempted.
internal static class InstallationActivationTarget
{
    // This selection must use the current, transaction-locked proof. The
    // caller still needs a one-use permit and DNS-pinned connector.
    internal static Uri SelectAuthorized(ValidatedManifest manifest,string kind,IReadOnlyCollection<string> approvedOrigins,IReadOnlyCollection<string> operatorOrigins)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(approvedOrigins);
        ArgumentNullException.ThrowIfNull(operatorOrigins);
        var target=kind switch
        {
            "challenge" => Challenge(manifest),
            "health" => Health(manifest),
            _ => throw new InvalidOperationException("INSTALL_PERMIT_TARGET_INVALID")
        };
        var origin=InstallationManifestProjection.Origin(target);
        var baseOrigin=InstallationManifestProjection.Origin(manifest.BaseUrl);
        if (!operatorOrigins.Contains(origin,StringComparer.Ordinal) ||
            (origin!=baseOrigin && !approvedOrigins.Contains(origin,StringComparer.Ordinal)))
            throw new InvalidOperationException("INSTALL_EGRESS_DENIED");
        return target;
    }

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
