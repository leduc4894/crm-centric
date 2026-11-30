using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class KeycloakNativeReconciliationTests
{
    [Theory]
    [InlineData("receiver")]
    [InlineData("gate")]
    [InlineData("malformed-scope-id")]
    [InlineData("valid")]
    public async Task Reconciliation_requires_exact_audience_mapper_and_scope_readback(string scenario)
    {
        var installation = Guid.NewGuid();
        var generation = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var scopeId = Guid.NewGuid();
        const string audience = "https://receiver.example";
        const string gate = "module-gate";
        var clientId = KeycloakClientProvision.ClientIdFor(installation, generation, audience);
        var scopeReads = 0;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(host => host.Listen(IPAddress.Loopback, 0));
        await using var server = builder.Build();
        var clientPath = $"/admin/realms/modules/clients/{operation:D}";
        object Note(string name, string note) => new { name, protocol = "openid-connect", protocolMapper = "oidc-usersessionmodel-note-mapper",
            config = new Dictionary<string,string> { ["user.session.note"] = note, ["claim.name"] = note, ["jsonType.label"] = "String",
                ["access.token.claim"] = "true", ["id.token.claim"] = "true", ["introspection.token.claim"] = "true" } };
        object Mapper(string name, string value)
        {
            var config = new Dictionary<string,string> { ["included.custom.audience"] = value, ["access.token.claim"] = "true", ["id.token.claim"] = "false",
                ["introspection.token.claim"] = "true", ["userinfo.token.claim"] = "false" };
            if (scenario == name) config["included.client.audience"] = "unexpected-fixture-client";
            return new { name = $"crm-{name}-audience", protocol = "openid-connect", protocolMapper = "oidc-audience-mapper", config };
        }
        server.MapGet($"/admin/realms/modules/client-scopes/{scopeId:D}", () => new {
            id = scopeId, name = "service_account", protocol = "openid-connect",
            attributes = new Dictionary<string,string> { ["include.in.token.scope"] = "false" },
            protocolMappers = new[] { Note("Client ID", "client_id"), Note("Client Host", "clientHost"), Note("Client IP Address", "clientAddress") }
        });
        server.MapGet(clientPath, () => new { id = operation, clientId, enabled = false, publicClient = false, serviceAccountsEnabled = true,
            fullScopeAllowed = false, standardFlowEnabled = false, directAccessGrantsEnabled = false, implicitFlowEnabled = false,
            protocol = "openid-connect", clientAuthenticatorType = "client-secret", attributes = new Dictionary<string,string> { ["access.token.lifespan"] = "300" } });
        var secret = new byte[32];
        server.MapGet(clientPath + "/client-secret", () => new { value = System.Buffers.Text.Base64Url.EncodeToString(secret) });
        server.MapGet(clientPath + "/default-client-scopes", () => new[] { new { name = "service_account",
            id = Interlocked.Increment(ref scopeReads) == 2 && scenario == "malformed-scope-id" ? "malformed" : scopeId.ToString("D") } });
        server.MapGet(clientPath + "/optional-client-scopes", () => Array.Empty<object>());
        server.MapGet(clientPath + "/protocol-mappers/models", () => new[] { Mapper("receiver", audience), Mapper("gate", gate) });
        await server.StartAsync();
        using var adapter = KeycloakClientProvision.CreateLoopbackFixture(new Uri(server.Urls.Single() + "/"),
            new KeycloakModuleIdentityScope("modules", "browser", scopeId));
        Assert.Equal(scenario == "valid", await adapter.ReconcileDisabledAsync("fixture", "modules", installation,
            generation, operation, audience, gate, [], secret, Guid.NewGuid(), default));
    }
}
