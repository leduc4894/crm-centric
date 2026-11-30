namespace Platform.Infrastructure.Integration;

// Derive destinations solely from the signed manifest and current approval.
internal static class InstallationIssuerAudiences
{
    internal static string[]? ApprovedScopes(VerifiedInstallationActivationProof proof,string audience)
    {
        var granted=proof.GrantedScopes.ToHashSet(StringComparer.Ordinal);
        var scopes=new HashSet<string>(StringComparer.Ordinal); var matchingAction=false;
        if (proof.Proof.Manifest.Document.TryGetProperty("actions",out var actions))
            foreach (var action in actions.EnumerateArray())
            {
                var endpoint=new Uri(action.GetProperty("endpoint").GetString()!,UriKind.Absolute);
                if (InstallationManifestProjection.Origin(endpoint)!=audience) continue;
                var required=action.GetProperty("requiredScopes").EnumerateArray().Select(scope => scope.GetString()!).ToArray();
                if (required.Any(scope => !granted.Contains(scope))) continue;
                matchingAction=true;
                foreach (var scope in required) scopes.Add(scope);
            }
        return matchingAction ? scopes.Order(StringComparer.Ordinal).ToArray() : null;
    }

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
