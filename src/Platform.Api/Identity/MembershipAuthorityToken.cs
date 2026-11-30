using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Platform.Api.Identity;

// Signed user evidence for the private listener. It grants no tenant permission.
internal sealed record MembershipAuthorityUser(string Issuer, string Subject, string Session, DateTimeOffset ExpiresAt, string TokenFingerprint)
{
    public override string ToString() => nameof(MembershipAuthorityUser);
}

internal static class MembershipAuthorityToken
{
    internal static async Task<MembershipAuthorityUser?> VerifyAsync(string token, string issuer, ICollection<SecurityKey> keys, Action<string>? failure=null)
    {
        MembershipAuthorityUser? Denied(string reason) { failure?.Invoke(reason); return null; }
        if (string.IsNullOrEmpty(token) || token.Length > 16384 || token.Count(c => c == '.') != 2) return Denied("FORMAT");
        byte[]? header = null, payload = null;
        try
        {
            var handler = new JsonWebTokenHandler();
            var jwt = handler.ReadJsonWebToken(token);
            header = Base64UrlEncoder.DecodeBytes(jwt.EncodedHeader);
            payload = Base64UrlEncoder.DecodeBytes(jwt.EncodedPayload);
            var options = new JsonDocumentOptions { AllowDuplicateProperties=false, MaxDepth=8 };
            using var h = JsonDocument.Parse(header, options);
            using var p = JsonDocument.Parse(payload, options);
            var claims = p.RootElement;
            var headers = h.RootElement;
            if (headers.TryGetProperty("jku",out _) || headers.TryGetProperty("jwk",out _) || headers.TryGetProperty("x5u",out _) ||
                headers.TryGetProperty("crit",out _) || string.IsNullOrWhiteSpace(jwt.Kid) || jwt.Alg != SecurityAlgorithms.RsaSha256 ||
                keys.SingleOrDefault(k => k.KeyId == jwt.Kid) is not { } key || key.KeySize < 2048) return Denied("KEY");
            var auth = await handler.ValidateTokenAsync(token,new TokenValidationParameters {
                ValidateIssuer=true,ValidIssuer=issuer,ValidateAudience=true,ValidAudience="membership-authority",
                IgnoreTrailingSlashWhenValidatingAudience=false,ValidateIssuerSigningKey=true,IssuerSigningKey=key,
                TryAllIssuerSigningKeys=false,RequireSignedTokens=true,ValidAlgorithms=[SecurityAlgorithms.RsaSha256],
                ValidateLifetime=true,RequireExpirationTime=true,ClockSkew=TimeSpan.Zero
            });
            if (!auth.IsValid) return Denied("SIGNATURE_OR_LIFETIME");
            if (!claims.GetProperty("iss").ValueEquals(issuer) ||
                !claims.GetProperty("typ").ValueEquals("Bearer") || !claims.GetProperty("azp").ValueEquals("crm-api") ||
                !jwt.Audiences.SequenceEqual(["membership-authority"]) ||
                claims.GetProperty("sub").GetString() is not {Length: >0 and <=2048} subject ||
                claims.GetProperty("sid").GetString() is not {Length: >0 and <=256} session ||
                string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(session)) return Denied("CLAIMS");
            var issued = DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("iat").GetInt64());
            var expires = DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("exp").GetInt64());
            var now = DateTimeOffset.UtcNow;
            if (issued > now || expires <= now || expires <= issued || expires-issued > TimeSpan.FromSeconds(60)) return Denied("TIME");
            var encoded=System.Text.Encoding.ASCII.GetBytes(token);
            try { return new(issuer,subject,session,expires,Convert.ToHexString(SHA256.HashData(encoded))); }
            finally { CryptographicOperations.ZeroMemory(encoded); }
        }
        catch (Exception error) when (error is ArgumentException or FormatException or InvalidOperationException or
            JsonException or KeyNotFoundException or SecurityTokenException or CryptographicException)
        { return Denied(error.GetType().Name); }
        finally
        {
            if (header is not null) CryptographicOperations.ZeroMemory(header);
            if (payload is not null) CryptographicOperations.ZeroMemory(payload);
        }
    }
}
