using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Platform.Infrastructure.Secrets;

internal static class OutboundAccessToken
{
    internal static async Task<bool> VerifyAsync(string token, IEnumerable<SecurityKey> enrolledKeys, string issuer,
        string clientId, string audience, IReadOnlyCollection<string> scopes)
    {
        if (token.Length is 0 or > 16384 || scopes.Count == 0) return false;
        var validation = await new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(token,
            new TokenValidationParameters {
                ValidateIssuer = true, ValidIssuer = issuer, ValidateAudience = true, ValidAudience = audience,
                ValidateLifetime = true, RequireExpirationTime = true, ClockSkew = TimeSpan.Zero,
                RequireSignedTokens = true, ValidateIssuerSigningKey = true, IssuerSigningKeys = enrolledKeys,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256], IncludeTokenOnFailedValidation = false,
                LogValidationExceptions = false, IgnoreTrailingSlashWhenValidatingAudience = false
            });
        if (!validation.IsValid || validation.SecurityToken is not JsonWebToken jwt) return false;
        using var document = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(jwt.EncodedPayload));
        var claims = document.RootElement;
        if (claims.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1)) return false;
        bool IsString(string name, string expected) =>
            claims.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.ValueEquals(expected);
        if (!IsString("typ", "Bearer") || !IsString("iss", issuer) || !IsString("azp", clientId)
            || !jwt.Audiences.SequenceEqual([audience], StringComparer.Ordinal)
            || !claims.TryGetProperty("scope", out var scope) || scope.ValueKind != JsonValueKind.String)
            return false;
        var granted = scope.GetString()!.Split(' ');
        return granted.Length == scopes.Count && granted.Distinct(StringComparer.Ordinal).Count() == granted.Length
            && new HashSet<string>(granted, StringComparer.Ordinal).SetEquals(scopes);
    }
}
