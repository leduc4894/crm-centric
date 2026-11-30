using System.Text.Json;
using System.Text.RegularExpressions;

namespace Platform.Infrastructure.Integration;

internal sealed class KeycloakModuleIdentityScope
{
    internal const string ScopeName = "service_account";
    internal string Realm { get; }
    internal Guid ScopeId { get; }

    internal KeycloakModuleIdentityScope(string realm, string browserRealm, Guid scopeId)
    {
        static bool Valid(string value) => value is not (null or "." or "..") &&
            Regex.IsMatch(value, @"\A[a-zA-Z0-9._-]{1,128}\z", RegexOptions.CultureInvariant);
        if (!Valid(realm) || !Valid(browserRealm) || scopeId == Guid.Empty ||
            string.Equals("master", realm, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(realm, browserRealm, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("INSTALL_ISSUER_CONFIGURATION_INVALID");
        Realm = realm;
        ScopeId = scopeId;
    }

    internal bool Matches(JsonElement scope)
    {
        try
        {
            if (scope.GetProperty("id").GetGuid() != ScopeId || scope.GetProperty("name").GetString() != ScopeName ||
                scope.GetProperty("protocol").GetString() != "openid-connect" ||
                scope.GetProperty("attributes").GetProperty("include.in.token.scope").GetString() != "false")
                return false;
            var mappers = scope.GetProperty("protocolMappers");
            if (mappers.GetArrayLength() != 3) return false;
            var remaining = new Dictionary<string,string>(StringComparer.Ordinal) {
                ["Client ID"] = "client_id", ["Client Host"] = "clientHost", ["Client IP Address"] = "clientAddress"
            };
            foreach (var mapper in mappers.EnumerateArray())
            {
                var config = mapper.GetProperty("config");
                if (!remaining.Remove(mapper.GetProperty("name").GetString() ?? "", out var note) ||
                    mapper.GetProperty("protocol").GetString() != "openid-connect" ||
                    mapper.GetProperty("protocolMapper").GetString() != "oidc-usersessionmodel-note-mapper" ||
                    config.GetPropertyCount() != 6 || config.GetProperty("user.session.note").GetString() != note ||
                    config.GetProperty("claim.name").GetString() != note || config.GetProperty("jsonType.label").GetString() != "String" ||
                    config.GetProperty("access.token.claim").GetString() != "true" || config.GetProperty("id.token.claim").GetString() != "true" ||
                    config.GetProperty("introspection.token.claim").GetString() != "true") return false;
            }
            return remaining.Count == 0;
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or FormatException) { return false; }
    }
}
