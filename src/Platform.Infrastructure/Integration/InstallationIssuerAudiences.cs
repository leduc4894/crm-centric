namespace Platform.Infrastructure.Integration;

// Derive destinations solely from the signed manifest and current approval.
internal static class InstallationIssuerAudiences
{
    internal static string[] Select(ValidatedManifest manifest,IReadOnlyCollection<string> grantedScopes,IReadOnlyCollection<string> approvedOrigins,IReadOnlyCollection<string> allowedOrigins)
    {
        ArgumentNullException.ThrowIfNull(manifest); ArgumentNullException.ThrowIfNull(grantedScopes);
        ArgumentNullException.ThrowIfNull(approvedOrigins); ArgumentNullException.ThrowIfNull(allowedOrigins);
        var result=new HashSet<string>(StringComparer.Ordinal); var baseOrigin=InstallationManifestProjection.Origin(manifest.BaseUrl);
        if (manifest.Document.TryGetProperty("actions",out var actions))
            foreach (var action in actions.EnumerateArray())
            {
                if (action.GetProperty("requiredScopes").EnumerateArray().Any(scope => !grantedScopes.Contains(scope.GetString()!,StringComparer.Ordinal))) continue;
                var endpoint=new Uri(action.GetProperty("endpoint").GetString()!,UriKind.Absolute);
                var origin=InstallationManifestProjection.Origin(endpoint);
                if (!allowedOrigins.Contains(origin,StringComparer.Ordinal) || origin!=baseOrigin && !approvedOrigins.Contains(origin,StringComparer.Ordinal))
                    throw new InvalidOperationException("INSTALL_EGRESS_DENIED");
                result.Add(origin);
            }
        return result.Order(StringComparer.Ordinal).ToArray();
    }
}
