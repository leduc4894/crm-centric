using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Platform.Api.Integration;

internal sealed record VerifiedIntegrationActionToken(string Issuer,string ClientId,string Audience,DateTimeOffset ExpiresAt,DateTimeOffset? NotBefore,ImmutableArray<string> Scopes,ImmutableArray<byte> TokenHash)
{
    internal ImmutableArray<string> SignedAudiences { get; init; }
    internal DateTimeOffset? IssuedAt { get; init; }
    internal bool RequiresAuthorizedParty { get; init; }
    public override string ToString() => nameof(VerifiedIntegrationActionToken);
}

// Signature and claim evidence only. The caller must obtain current trusted keys,
// prove issuer client_id/purpose immutability, perform live introspection, bind
// receiver identity and mapping, and authorize under current trust in the same
// transaction as replay reservation. Not registered as an authentication path.
internal static class IntegrationActionTokenValidator
{
    internal static async Task<VerifiedIntegrationActionToken?> ValidateAsync(string token,string issuer,string audience,IReadOnlyCollection<SecurityKey> keys,IReadOnlyCollection<string> algorithms,bool requireAuthorizedParty=false)
    {
        if (string.IsNullOrEmpty(token) || token.Length>16384 || token.Count(c => c=='.')!=2 ||
            string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience) || keys.Count==0 || algorithms.Count==0 ||
            algorithms.Any(a => a is not (SecurityAlgorithms.RsaSha256 or SecurityAlgorithms.EcdsaSha256)) ||
            algorithms.Distinct(StringComparer.Ordinal).Count()!=algorithms.Count ||
            keys.Any(k => string.IsNullOrWhiteSpace(k.KeyId) || k is not (RsaSecurityKey or ECDsaSecurityKey) || k.KeySize<256 || (k is RsaSecurityKey && k.KeySize<2048)) ||
            keys.Select(k => k.KeyId).Distinct(StringComparer.Ordinal).Count()!=keys.Count) return null;
        byte[]? headerBytes=null,payloadBytes=null;
        try
        {
            var handler=new JsonWebTokenHandler();
            if (!handler.CanReadToken(token)) return null;
            var jwt=handler.ReadJsonWebToken(token);
            headerBytes=Base64UrlEncoder.DecodeBytes(jwt.EncodedHeader);
            payloadBytes=Base64UrlEncoder.DecodeBytes(jwt.EncodedPayload);
            using var header=JsonDocument.Parse(headerBytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=4 });
            using var payload=JsonDocument.Parse(payloadBytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
            var h=header.RootElement; var p=payload.RootElement;
            if (h.ValueKind!=JsonValueKind.Object || p.ValueKind!=JsonValueKind.Object ||
                !h.TryGetProperty("alg",out var alg) || alg.ValueKind!=JsonValueKind.String || alg.GetString() is not { } algorithm || !algorithms.Contains(algorithm,StringComparer.Ordinal) ||
                !h.TryGetProperty("kid",out var kid) || kid.ValueKind!=JsonValueKind.String || kid.GetString() is not { Length:>0 } keyId ||
                h.TryGetProperty("crit",out _) || h.TryGetProperty("jku",out _) || h.TryGetProperty("jwk",out _) || h.TryGetProperty("x5u",out _) ||
                keys.SingleOrDefault(k => k.KeyId==keyId) is not { } selected) return null;
            var parameters=new TokenValidationParameters
            {
                ValidateIssuer=true,ValidIssuer=issuer,IssuerValidator=(value,_,_) => string.Equals(value,issuer,StringComparison.Ordinal) ? value : throw new SecurityTokenInvalidIssuerException(),
                ValidateAudience=true,ValidAudience=audience,IgnoreTrailingSlashWhenValidatingAudience=false,
                ValidateIssuerSigningKey=true,IssuerSigningKey=selected,RequireSignedTokens=true,TryAllIssuerSigningKeys=false,
                ValidateLifetime=true,RequireExpirationTime=true,ClockSkew=TimeSpan.Zero,ValidAlgorithms=algorithms,
                CryptoProviderFactory=new CryptoProviderFactory { CacheSignatureProviders=false }
            };
            var verified=await handler.ValidateTokenAsync(token,parameters);
            if (!verified.IsValid || !p.TryGetProperty("iss",out var iss) || iss.ValueKind!=JsonValueKind.String || !iss.ValueEquals(issuer) ||
                !p.TryGetProperty("typ",out var typ) || typ.ValueKind!=JsonValueKind.String || !typ.ValueEquals("Bearer") ||
                !p.TryGetProperty("client_id",out var client) || client.ValueKind!=JsonValueKind.String || string.IsNullOrWhiteSpace(client.GetString()) ||
                (requireAuthorizedParty && (!p.TryGetProperty("azp",out var party) || party.ValueKind!=JsonValueKind.String || !party.ValueEquals(client.GetString()))) ||
                !p.TryGetProperty("exp",out var exp) || exp.ValueKind!=JsonValueKind.Number || !exp.TryGetInt64(out var expiry) ||
                (p.TryGetProperty("nbf",out var nbf) && (nbf.ValueKind!=JsonValueKind.Number || !nbf.TryGetInt64(out _))) ||
                !p.TryGetProperty("aud",out var aud) || !ValidAudience(aud,audience)) return null;
            var scopes=ImmutableArray<string>.Empty;
            if (p.TryGetProperty("scope",out var scope))
            {
                if (scope.ValueKind!=JsonValueKind.String || scope.GetString() is not { Length:>0 } text) return null;
                var parts=text.Split(' ');
                if (parts.Any(part => part.Length==0 || part.Any(c => c<'!' || c>'~' || c is '"' or '\\'))) return null;
                scopes=[.. parts.Distinct(StringComparer.Ordinal)];
                if (requireAuthorizedParty && parts.Length!=scopes.Length) return null;
            }
            var notBefore=nbf.ValueKind==JsonValueKind.Number ? DateTimeOffset.FromUnixTimeSeconds(nbf.GetInt64()) : (DateTimeOffset?)null;
            var tokenBytes=Encoding.UTF8.GetBytes(token); byte[]? digest=null;
            try
            {
                digest=SHA256.HashData(tokenBytes);
                return new(issuer,client.GetString()!,audience,DateTimeOffset.FromUnixTimeSeconds(expiry),notBefore,scopes,ImmutableArray.CreateRange(digest)) {
                    RequiresAuthorizedParty=requireAuthorizedParty,
                    SignedAudiences=aud.ValueKind==JsonValueKind.String ? [aud.GetString()!] : [.. aud.EnumerateArray().Select(item=>item.GetString()!)],
                    IssuedAt=p.TryGetProperty("iat",out var issued) && issued.ValueKind==JsonValueKind.Number && issued.TryGetInt64(out var seconds)
                        ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null
                };
            }
            finally { CryptographicOperations.ZeroMemory(tokenBytes); if (digest is not null) CryptographicOperations.ZeroMemory(digest); }
        }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException or InvalidOperationException or SecurityTokenException)
        { return null; }
        finally
        {
            if (headerBytes is not null) CryptographicOperations.ZeroMemory(headerBytes);
            if (payloadBytes is not null) CryptographicOperations.ZeroMemory(payloadBytes);
        }
    }

    internal static bool ValidAudience(JsonElement aud,string expected)
    {
        if (aud.ValueKind==JsonValueKind.String) return aud.ValueEquals(expected);
        if (aud.ValueKind!=JsonValueKind.Array) return false;
        var values=new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in aud.EnumerateArray())
            if (item.ValueKind!=JsonValueKind.String || item.GetString() is not { Length:>0 } value || !values.Add(value)) return false;
        return values.Contains(expected);
    }
}
