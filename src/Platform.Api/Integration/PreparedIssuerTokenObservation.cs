using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;
using Platform.Infrastructure.Integration;

namespace Platform.Api.Integration;

// Internal preflight. Enrollment must supply the issuer, generation, manifest-derived scopes,
// pinned transports and introspection credential. It never enables or modifies a client.
internal static class PreparedIssuerTokenObservation
{
    internal static async Task<DateTimeOffset> ObserveAsync(Guid installation,Guid generation,string issuer,string audience,string gateClient,
        IReadOnlyCollection<string> approvedScopes,string token,IntegrationJwksClient jwks,IntegrationIntrospectionClient introspection,
        ReadOnlyMemory<byte> gateSecret,Guid correlation,CancellationToken ct)
    {
        if (correlation==Guid.Empty) correlation=Guid.NewGuid();
        BootstrapProcessingException Denied() => new("INSTALL_ISSUER_OBSERVATION_DENIED",correlation,new InvalidOperationException());
        if (installation==Guid.Empty || generation==Guid.Empty || string.IsNullOrEmpty(audience) || string.IsNullOrEmpty(gateClient) ||
            audience==gateClient || approvedScopes.Count>128 || approvedScopes.Distinct(StringComparer.Ordinal).Count()!=approvedScopes.Count) throw Denied();
        try
        {
            using var keys=await jwks.FetchAsync(correlation,ct);
            var signed=await IntegrationActionTokenValidator.ValidateAsync(token,issuer,audience,keys.Keys,[SecurityAlgorithms.RsaSha256],requireAuthorizedParty:true);
            if (signed is null || signed.ClientId!=KeycloakClientProvision.ClientIdFor(installation,generation,audience) ||
                !signed.SignedAudiences.ToHashSet(StringComparer.Ordinal).SetEquals([audience,gateClient]) ||
                !signed.Scopes.ToHashSet(StringComparer.Ordinal).SetEquals(approvedScopes) ||
                signed.IssuedAt is not {} issued || issued>DateTimeOffset.UtcNow || signed.ExpiresAt<=issued ||
                signed.ExpiresAt-issued>TimeSpan.FromMinutes(5) || !keys.IsFresh) throw Denied();
            var digest=signed.TokenHash.ToArray();
            try
            {
                using var response=await introspection.IntrospectAsync(token,digest,gateClient,gateSecret,correlation,ct);
                if (!IntegrationIntrospectionVerifier.Matches(response.Bytes,signed) || !response.IsFresh || !keys.IsFresh ||
                    signed.ExpiresAt<=DateTimeOffset.UtcNow) throw Denied();
                return signed.ExpiresAt;
            }
            finally { CryptographicOperations.ZeroMemory(digest); }
        }
        catch (IntegrationIntrospectionException error)
        { throw new BootstrapProcessingException("INSTALL_ISSUER_OBSERVATION_UNAVAILABLE",correlation,error); }
    }
}
