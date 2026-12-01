using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Integration.Fixtures;
using Microsoft.IdentityModel.Tokens;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class OutboundIssuerTests
{
    [Fact]
    public async Task Keycloak_client_credentials_bind_exact_scope_audience_issuer_and_client()
    {
        const string clientId = "panel-registration", audience = "independent-panel", scope = "panel.read";
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var realm = JsonSerializer.SerializeToUtf8Bytes(new {
            realm = "outbound", enabled = true,
            defaultDefaultClientScopes = Array.Empty<string>(), defaultOptionalClientScopes = Array.Empty<string>(),
            clientScopes = new[] { new { name = scope, protocol = "openid-connect",
                attributes = new Dictionary<string,string> { ["include.in.token.scope"] = "true" } } },
            clients = new[] { new { clientId, secret, publicClient = false, enabled = true, protocol = "openid-connect",
                serviceAccountsEnabled = true, standardFlowEnabled = false, directAccessGrantsEnabled = false,
                fullScopeAllowed = false, defaultClientScopes = Array.Empty<string>(), optionalClientScopes = new[] { scope },
                protocolMappers = new[] { new { name = "receiver", protocol = "openid-connect",
                    protocolMapper = "oidc-audience-mapper", config = new Dictionary<string,string>
                    { ["included.custom.audience"] = audience, ["access.token.claim"] = "true" } } }
            } }
        });
        var builder = new ContainerBuilder(ContainerImages.Pins["KEYCLOAK_IMAGE"])
            .WithPortBinding(8080, true)
            .WithResourceMapping(realm, "/opt/keycloak/data/import/outbound-realm.json")
            .WithCommand("start-dev", "--import-realm")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080)
                .ForPath("/realms/outbound/.well-known/openid-configuration")));
        if (Environment.GetEnvironmentVariable("CI_RESOURCE_OWNER") is { } owner)
            builder = builder.WithLabel("io.crm-centric.ci-owner", owner);
        await using var keycloak = builder.Build();
        await keycloak.StartAsync();
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var issuer = $"http://{keycloak.Hostname}:{keycloak.GetMappedPublicPort(8080)}/realms/outbound";
        using var grant = await http.PostAsync(issuer + "/protocol/openid-connect/token", new FormUrlEncodedContent(
            new Dictionary<string,string> { ["grant_type"] = "client_credentials", ["client_id"] = clientId,
                ["client_secret"] = secret, ["scope"] = scope }));
        Assert.True(grant.IsSuccessStatusCode);
        using var payload = await grant.Content.ReadFromJsonAsync<JsonDocument>();
        var token = payload!.RootElement.GetProperty("access_token").GetString()!;
        var keys = new JsonWebKeySet(await http.GetStringAsync(issuer + "/protocol/openid-connect/certs")).GetSigningKeys();
        Assert.True(await OutboundAccessToken.VerifyAsync(token, keys, issuer, clientId, audience, [scope]));
        Assert.False(await OutboundAccessToken.VerifyAsync(token, keys, issuer, clientId, "another", [scope]));
        Assert.False(await OutboundAccessToken.VerifyAsync(token, keys, issuer, "another", audience, [scope]));
        Assert.False(await OutboundAccessToken.VerifyAsync(token, keys, issuer + "/another", clientId, audience, [scope]));
        Assert.False(await OutboundAccessToken.VerifyAsync(token, keys, issuer, clientId, audience, ["admin"]));
    }
}
