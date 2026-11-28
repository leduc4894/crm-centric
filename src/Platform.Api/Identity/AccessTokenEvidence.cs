using System.Security.Claims;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Platform.Api.Identity;

internal sealed class RequireAccessToken;

public static class AccessTokenEvidence
{
    // Call only after signature, issuer, audience, algorithm and lifetime validation.
    // JWT handlers may flatten arrays or collapse duplicate JSON properties.
    public static bool ValidateInstallationClaims(ClaimsPrincipal principal, SecurityToken token, string issuer, string audience)
    {
        if (token is not JsonWebToken jwt) return false;
        try
        {
            using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(jwt.EncodedPayload));
            if (payload.RootElement.ValueKind != JsonValueKind.Object) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            JsonElement iss = default, sub = default, aud = default, typ = default, exp = default, nbf = default, scope = default;
            foreach (var property in payload.RootElement.EnumerateObject())
            {
                if (!seen.Add(property.Name)) return false;
                switch (property.Name)
                {
                    case "iss": iss = property.Value; break;
                    case "sub": sub = property.Value; break;
                    case "aud": aud = property.Value; break;
                    case "typ": typ = property.Value; break;
                    case "exp": exp = property.Value; break;
                    case "nbf": nbf = property.Value; break;
                    case "scope": scope = property.Value; break;
                }
            }
            if (iss.ValueKind != JsonValueKind.String || !iss.ValueEquals(issuer) ||
                sub.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(sub.GetString()) ||
                typ.ValueKind != JsonValueKind.String || !typ.ValueEquals("Bearer") ||
                exp.ValueKind != JsonValueKind.Number || !exp.TryGetInt64(out _) ||
                (nbf.ValueKind != JsonValueKind.Undefined && (nbf.ValueKind != JsonValueKind.Number || !nbf.TryGetInt64(out _)))) return false;
            var issuers = principal.FindAll("iss").ToArray();
            var subjects = principal.FindAll("sub").ToArray();
            if (issuers.Length != 1 || subjects.Length != 1 || issuers[0].Value != issuer || subjects[0].Value != sub.GetString()) return false;
            var validAudience = aud.ValueKind == JsonValueKind.String && aud.ValueEquals(audience);
            if (aud.ValueKind == JsonValueKind.Array)
            {
                var values = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in aud.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(item.GetString()) || !values.Add(item.GetString()!)) return false;
                }
                validAudience = values.Contains(audience);
            }
            if (!validAudience) return false;
            if (scope.ValueKind != JsonValueKind.Undefined)
            {
                if (scope.ValueKind != JsonValueKind.String || scope.GetString() is not { Length: > 0 } text) return false;
                if (text.Split(' ').Any(part => part.Length == 0 || part.Any(c => c < '!' || c > '~' || c is '"' or '\\'))) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    // The handler flattens JSON arrays and can collapse duplicate object members.
    // Inspect the signed payload after bearer validation, while those distinctions still exist.
    public static bool ValidatePurposeAndFilterEmail(ClaimsPrincipal principal, SecurityToken token)
    {
        var isAccessToken = false;
        if (token is JsonWebToken jwt)
        {
            using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(jwt.EncodedPayload));
            var tokenTypes = 0;
            var emails = 0;
            var verified = 0;
            var validEmail = true;
            foreach (var property in payload.RootElement.EnumerateObject())
            {
                if (property.NameEquals("typ"))
                {
                    tokenTypes++;
                    isAccessToken = property.Value.ValueKind == JsonValueKind.String && property.Value.ValueEquals("Bearer");
                }
                else if (property.NameEquals("email"))
                {
                    emails++;
                    validEmail &= property.Value.ValueKind == JsonValueKind.String;
                }
                else if (property.NameEquals("email_verified"))
                {
                    verified++;
                    validEmail &= property.Value.ValueKind == JsonValueKind.True;
                }
            }
            isAccessToken &= tokenTypes == 1;
            if (isAccessToken && validEmail && emails == 1 && verified == 1)
                return true;
        }

        foreach (var identity in principal.Identities)
            foreach (var claim in identity.FindAll("email_verified").ToArray())
                identity.RemoveClaim(claim);
        return isAccessToken;
    }
}
