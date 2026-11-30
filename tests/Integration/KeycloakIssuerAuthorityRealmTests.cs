using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Integration.Fixtures;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class KeycloakIssuerAuthorityRealmTests
{
    [Fact]
    public async Task Module_authority_can_prepare_disabled_identity_but_cannot_install_inline_mappers_or_manage_browser_realm()
    {
        await using var issuer = new KeycloakGateFixture();
        await issuer.StartAsync("https://receiver.example", default);
        using var bootstrap = new HttpClient { BaseAddress = issuer.Endpoint };
        bootstrap.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issuer.AdminToken);
        const string realm = "modules";
        const string authorityId = "crm-preparation-authority";
        var password = Guid.NewGuid().ToString("N");
        using var createRealm = await bootstrap.PostAsJsonAsync("admin/realms", new { realm, enabled = true, sslRequired = "none" });
        Assert.Equal(HttpStatusCode.Created, createRealm.StatusCode);
        var realmPath = $"admin/realms/{realm}";
        using var createAuthority = await bootstrap.PostAsJsonAsync($"{realmPath}/clients", new {
            clientId = authorityId, secret = password, enabled = true, publicClient = false, serviceAccountsEnabled = true,
            standardFlowEnabled = false, directAccessGrantsEnabled = false, fullScopeAllowed = true
        });
        Assert.Equal(HttpStatusCode.Created, createAuthority.StatusCode);
        var authorityUuid = createAuthority.Headers.Location!.Segments.Last();
        using var account = JsonDocument.Parse(await bootstrap.GetByteArrayAsync($"{realmPath}/clients/{authorityUuid}/service-account-user"));
        using var management = JsonDocument.Parse(await bootstrap.GetByteArrayAsync($"{realmPath}/clients?clientId=realm-management"));
        var managementUuid = Assert.Single(management.RootElement.EnumerateArray()).GetProperty("id").GetString();
        using var role = JsonDocument.Parse(await bootstrap.GetByteArrayAsync($"{realmPath}/clients/{managementUuid}/roles/manage-clients"));
        var accountUuid = account.RootElement.GetProperty("id").GetString();
        using var assign = await bootstrap.PostAsJsonAsync($"{realmPath}/users/{accountUuid}/role-mappings/clients/{managementUuid}", new[] { role.RootElement });
        Assert.Equal(HttpStatusCode.NoContent, assign.StatusCode);
        using var scopes = JsonDocument.Parse(await bootstrap.GetByteArrayAsync($"{realmPath}/client-scopes"));
        var adminScope = scopes.RootElement.EnumerateArray().Single(s => s.GetProperty("name").GetString() == "kc-admin-api").GetProperty("id").GetString();
        using var bind = await bootstrap.PutAsync($"{realmPath}/clients/{authorityUuid}/default-client-scopes/{adminScope}", null);
        Assert.Equal(HttpStatusCode.NoContent, bind.StatusCode);

        using var oidc = new HttpClient { BaseAddress = issuer.Endpoint };
        Task<HttpResponseMessage> Token(string clientId, string secret) => oidc.PostAsync($"realms/{realm}/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string,string> { ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_secret"] = secret }));
        using var authenticated = await Token(authorityId, password);
        Assert.Equal(HttpStatusCode.OK, authenticated.StatusCode);
        using var issued = JsonDocument.Parse(await authenticated.Content.ReadAsByteArrayAsync());
        var token = issued.RootElement.GetProperty("access_token").GetString()!;
        using var authority = new HttpClient { BaseAddress = issuer.Endpoint };
        authority.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var browserClients = JsonDocument.Parse(await bootstrap.GetByteArrayAsync($"admin/realms/fixture/clients?clientId={KeycloakGateFixture.GateClientId}"));
        var browserClient = Assert.Single(browserClients.RootElement.EnumerateArray()).GetProperty("id").GetString();
        using var denied = await authority.PutAsJsonAsync($"admin/realms/fixture/clients/{browserClient}", new { enabled = true });
        Assert.Contains(denied.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized });

        // A role held only in the module realm must nevertheless manage multiple clients there.
        var disabledSecret = Guid.NewGuid().ToString("N");
        var disabledUuid = Guid.NewGuid().ToString("D");
        const string disabledId = "module-isolation-probe";
        using var second = await authority.PostAsJsonAsync($"{realmPath}/clients", new {
            id = disabledUuid, clientId = disabledId, secret = disabledSecret, enabled = false,
            publicClient = false, serviceAccountsEnabled = true, standardFlowEnabled = false, directAccessGrantsEnabled = false
        });
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(disabledUuid, second.Headers.Location!.Segments.Last());
        using var ownRealm = JsonDocument.Parse(await authority.GetByteArrayAsync($"{realmPath}/clients/{disabledUuid}"));
        Assert.False(ownRealm.RootElement.GetProperty("enabled").GetBoolean());
        using var refused = await Token(disabledId, disabledSecret);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        using var withMapper = await authority.PostAsJsonAsync($"{realmPath}/clients", new {
            clientId = "module-audience-probe", enabled = false,
            protocolMappers = new[] { new { name = "crm-receiver-audience", protocol = "openid-connect", protocolMapper = "oidc-audience-mapper",
                config = new Dictionary<string,string> { ["included.custom.audience"] = "https://receiver.example", ["access.token.claim"] = "true" } } }
        });
        Assert.Equal(HttpStatusCode.Forbidden, withMapper.StatusCode);
        using var provision = KeycloakClientProvision.CreateLoopbackFixture(issuer.Endpoint);
        var bytes = RandomNumberGenerator.GetBytes(32);
        var correlation = Guid.NewGuid();
        try
        {
            var failed = await Assert.ThrowsAsync<KeycloakClientProvisionException>(() =>
                provision.CreateDisabledAsync(token, realm, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                    "https://receiver.example", "module-gate", [], bytes, correlation, default));
            Assert.Equal("INSTALL_ISSUER_PROVISION_UNKNOWN", failed.Reason);
            Assert.Equal(correlation, failed.CorrelationId);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
