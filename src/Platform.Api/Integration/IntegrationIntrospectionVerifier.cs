using System.Text.Json;

namespace Platform.Api.Integration;

// Strict response comparison only. The caller must make a fresh, authenticated
// TLS introspection request for the SAME token, bind its response to that
// request and revalidate all trust/mapping/expiry under the allow transaction.
internal static class IntegrationIntrospectionVerifier
{
    internal static bool Matches(ReadOnlyMemory<byte> body,VerifiedIntegrationActionToken token)
    {
        if (body.Length is <1 or >16384) return false;
        try
        {
            using var document=JsonDocument.Parse(body,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
            var root=document.RootElement;
            if (root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("active",out var active) || active.ValueKind!=JsonValueKind.True ||
                !root.TryGetProperty("iss",out var issuer) || issuer.ValueKind!=JsonValueKind.String || !issuer.ValueEquals(token.Issuer) ||
                !root.TryGetProperty("client_id",out var client) || client.ValueKind!=JsonValueKind.String || !client.ValueEquals(token.ClientId) ||
                (token.RequiresAuthorizedParty && (!root.TryGetProperty("azp",out var party) || party.ValueKind!=JsonValueKind.String || !party.ValueEquals(token.ClientId))) ||
                !root.TryGetProperty("aud",out var audience) || !IntegrationActionTokenValidator.ValidAudience(audience,token.Audience) ||
                !root.TryGetProperty("exp",out var expiry) || expiry.ValueKind!=JsonValueKind.Number || !expiry.TryGetInt64(out var exp) || exp!=token.ExpiresAt.ToUnixTimeSeconds()) return false;
            if (token.RequiresAuthorizedParty)
            {
                if (token.SignedAudiences.IsDefaultOrEmpty) return false;
                var sampled=audience.ValueKind==JsonValueKind.String ? [audience.GetString()!] :
                    audience.EnumerateArray().Select(item=>item.GetString()!).ToArray();
                if (!token.SignedAudiences.ToHashSet(StringComparer.Ordinal).SetEquals(sampled)) return false;
            }
            if (!root.TryGetProperty("scope",out var scope)) return token.Scopes.IsEmpty;
            if (scope.ValueKind!=JsonValueKind.String || scope.GetString() is not { Length:>0 } text) return false;
            var parts=text.Split(' ');
            if (parts.Any(part => part.Length==0 || part.Any(c => c<'!' || c>'~' || c is '"' or '\\'))) return false;
            var distinct=parts.ToHashSet(StringComparer.Ordinal);
            return (!token.RequiresAuthorizedParty || distinct.Count==parts.Length) && distinct.SetEquals(token.Scopes);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException) { return false; }
    }
}
