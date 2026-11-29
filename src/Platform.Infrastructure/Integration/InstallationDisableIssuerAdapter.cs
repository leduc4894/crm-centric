namespace Platform.Infrastructure.Integration;

// The trusted operator profile must supply the configured origin, realm,
// pinned client and admin credential. This does not establish that profile's
// provenance or register the worker for production use.
internal static class InstallationDisableIssuerAdapter
{
    internal static Task<bool> DisableAsync(InstallationDisableIssuer target,string profileOrigin,string profileRealm,
        KeycloakClientDisable client,string adminToken,CancellationToken ct)
    {
        if (target is null || client is null || string.IsNullOrEmpty(profileOrigin) || string.IsNullOrEmpty(profileRealm) ||
            !client.MatchesOrigin(profileOrigin) || !string.Equals(target.AdminOrigin,profileOrigin,StringComparison.Ordinal) ||
            !string.Equals(target.Realm,profileRealm,StringComparison.Ordinal) ||
            !string.Equals(target.Issuer,profileOrigin+"/realms/"+profileRealm,StringComparison.Ordinal)) return Task.FromResult(false);
        return client.DisableAsync(adminToken,target.Realm,target.ClientUuid,target.ClientId,target.CorrelationId,ct);
    }
}
