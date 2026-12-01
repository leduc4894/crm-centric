using System.Net;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace Integration;

public sealed class DirectCredentialRouteFenceTests : DefinitionEndpointFixture
{
    private const string Root = "/api/v1/integrations/connections";
    private const string Scope = "integrations.install";

    [Fact]
    public async Task MissingWorkerGrantLeavesOtherCrmRoutesAvailable()
    {
        await using var waiting = new ApiFactory(new Dictionary<string,string?>
        {
            ["ConnectionStrings:Platform"] = db.ApplicationConnectionString,
            ["Oidc:Issuer"] = issuer.Issuer.AbsoluteUri,
            ["Oidc:Audience"] = "crm-api",
            ["Oidc:MetadataAddress"] = new Uri(issuer.Issuer, ".well-known/openid-configuration").AbsoluteUri,
            ["DirectCredentials:Worker:Enabled"] = "true",
            ["DirectCredentials:Worker:FenceDirectory"] = "/dev/shm/nonexistent-" + Guid.NewGuid().ToString("N")
        });
        // WebApplicationFactory injects its configuration after Program's early registration.
        using var configured = waiting.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            Microsoft.Extensions.DependencyInjection.ServiceCollectionHostedServiceExtensions.AddHostedService<Platform.Api.Operations.DirectCredentialWorkerHost>(services)));
        using var client = configured.CreateClient();
        var hosted = (IEnumerable<Microsoft.Extensions.Hosting.IHostedService>)configured.Services.GetService(typeof(IEnumerable<Microsoft.Extensions.Hosting.IHostedService>))!;
        Assert.Contains(hosted, service => service is Platform.Api.Operations.DirectCredentialWorkerHost worker && worker.RestoreChallenge is not null);
        using var request = new HttpRequestMessage(HttpMethod.Post, Root) { Content = new StringContent("{\"name\":\"Available\",\"baseUrl\":\"https://example.test\"}", System.Text.Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", issuer.IssueToken(new() { Subject = "owner", Role = "owner", Scope = Scope }));
        request.Headers.Add("X-Tenant-Id", tenant.ToString());
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task ExistingConnectionFailsClosedForEveryCredentialRouteWithoutReadingOrMutating()
    {
        using var created = await Send(HttpMethod.Post, Root, """{"name":"Connection","baseUrl":"https://example.test"}""", scope: Scope);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = body.RootElement.GetProperty("id").GetGuid();
        var before = await Count("integration.direct_credential_operations", tenant);
        foreach (var request in Requests(id))
        {
            using var response = await Send(request.Method, "https://localhost" + request.Path, body: request.Method == HttpMethod.Put ? "invalid sensitive input" : null, scope: Scope);
            await Problem(response, HttpStatusCode.ServiceUnavailable, "DIRECT_RESTORE_FENCE_REQUIRED");
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.DoesNotContain("invalid sensitive input", await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(before, await Count("integration.direct_credential_operations", tenant));
    }

    [Fact]
    public async Task FenceStillEnforcesAuthenticationScopeMembershipAndTenantConcealment()
    {
        using var created = await Send(HttpMethod.Post, Root, """{"name":"Connection","baseUrl":"https://example.test"}""", scope: Scope);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = body.RootElement.GetProperty("id").GetGuid();
        foreach (var request in Requests(id))
        {
            using var anon = await Send(request.Method, "https://localhost" + request.Path, anonymous: true);
            Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
            Assert.Equal("no-store", anon.Headers.CacheControl?.ToString());
            using var noScope = await Send(request.Method, "https://localhost" + request.Path);
            await Problem(noScope, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
            using var member = await Send(request.Method, "https://localhost" + request.Path, subject: "agent", scope: Scope);
            await Problem(member, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
            using var foreign = await Send(request.Method, "https://localhost" + request.Path, subject: "other", selected: other.ToString(), scope: Scope);
            await Problem(foreign, HttpStatusCode.NotFound, "NOT_FOUND");
        }
    }

    [Fact]
    public async Task InvalidRouteIdentifiersAreRejectedSafely()
    {
        using var created = await Send(HttpMethod.Post, Root, """{"name":"Connection","baseUrl":"https://example.test"}""", scope: Scope);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = body.RootElement.GetProperty("id").GetGuid();
        using var invalidSlot = await Send(HttpMethod.Delete, $"https://localhost{Root}/{id}/credentials/not-a-slot", scope: Scope);
        await Problem(invalidSlot, HttpStatusCode.BadRequest, "REQUEST_INVALID");
        using var invalidOperation = await Send(HttpMethod.Get, $"https://localhost{Root}/{id}/credential-operations/not-a-uuid", scope: Scope);
        await Problem(invalidOperation, HttpStatusCode.BadRequest, "REQUEST_INVALID");
    }

    [Fact]
    public async Task CredentialWritesRequireTlsOrExactTrustedTerminator()
    {
        using var created = await Send(HttpMethod.Post, Root, """{"name":"Connection","baseUrl":"https://example.test"}""", scope: Scope);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = body.RootElement.GetProperty("id").GetGuid();
        await using var proxyFactory = new ApiFactory(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Platform"] = db.ApplicationConnectionString,
            ["Oidc:Issuer"] = issuer.Issuer.AbsoluteUri,
            ["Oidc:Audience"] = "crm-api",
            ["Oidc:MetadataAddress"] = new Uri(issuer.Issuer, ".well-known/openid-configuration").AbsoluteUri,
            ["Oidc:AllowHttpLoopback"] = "true",
            ["DirectCredentials:TrustedTlsProxy"] = "192.0.2.10"
        });
        foreach (var (peer, scheme, forwarded, expected, reason) in new[]
        {
            ("192.0.2.11", "http", "", 400, "HTTPS_REQUIRED"),
            ("192.0.2.11", "http", "https", 400, "HTTPS_REQUIRED"),
            ("192.0.2.10", "http", "https,http", 400, "HTTPS_REQUIRED"),
            ("192.0.2.10", "http", "https", 503, "DIRECT_RESTORE_FENCE_REQUIRED"),
            ("192.0.2.11", "https", "", 503, "DIRECT_RESTORE_FENCE_REQUIRED")
        })
        {
            var result = await proxyFactory.Server.SendAsync(context =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                context.Request.Scheme = scheme;
                context.Request.Method = "PUT";
                context.Request.Path = $"{Root}/{id}/credentials/inbound-hmac";
                context.Request.Headers.Authorization = "Bearer " + issuer.IssueToken(new() { Subject = "owner", Role = "owner", Scope = Scope });
                context.Request.Headers["X-Tenant-Id"] = tenant.ToString();
                context.Request.Headers["X-Forwarded-Proto"] = forwarded;
            });
            Assert.Equal(expected, result.Response.StatusCode);
            Assert.Equal("no-store", result.Response.Headers.CacheControl.ToString());
            using var json = await JsonDocument.ParseAsync(result.Response.Body);
            Assert.Equal(reason, json.RootElement.GetProperty("reasonToken").GetString());
            Assert.Equal(result.Response.Headers["X-Correlation-Id"].ToString(), json.RootElement.GetProperty("correlationId").GetString());
        }
    }

    [Fact]
    public async Task CredentialRouteRejectsAutomaticForwardingEvenOnHttps()
    {
        await using var misconfigured = new ApiFactory(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Platform"] = db.ApplicationConnectionString,
            ["Oidc:Issuer"] = issuer.Issuer.AbsoluteUri,
            ["Oidc:Audience"] = "crm-api",
            ["Oidc:MetadataAddress"] = new Uri(issuer.Issuer, ".well-known/openid-configuration").AbsoluteUri,
            ["Oidc:AllowHttpLoopback"] = "true",
            ["FORWARDEDHEADERS_ENABLED"] = "true"
        });
        var response = await misconfigured.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.Scheme = "https";
            context.Request.Method = "PUT";
            context.Request.Path = $"{Root}/{Guid.NewGuid()}/credentials/inbound-hmac";
        });
        Assert.Equal(503, response.Response.StatusCode);
        Assert.Equal("no-store", response.Response.Headers.CacheControl.ToString());
        using var body = await JsonDocument.ParseAsync(response.Response.Body);
        Assert.Equal("TLS_CONFIGURATION_INVALID", body.RootElement.GetProperty("reasonToken").GetString());
        Assert.Equal(response.Response.Headers["X-Correlation-Id"].ToString(), body.RootElement.GetProperty("correlationId").GetString());
    }

    private static (HttpMethod Method, string Path)[] Requests(Guid id) =>
    [
        (HttpMethod.Get, $"{Root}/{id}/credentials"),
        (HttpMethod.Put, $"{Root}/{id}/credentials/inbound-hmac"),
        (HttpMethod.Delete, $"{Root}/{id}/credentials/inbound-hmac"),
        (HttpMethod.Post, $"{Root}/{id}/credentials/inbound-hmac/test"),
        (HttpMethod.Get, $"{Root}/{id}/credential-operations/{Guid.NewGuid()}")
    ];
}
