using System.Net;
using System.Text.Json;
using Xunit;

namespace Integration;

public sealed class DirectCredentialRouteFenceTests : DefinitionEndpointFixture
{
    private const string Root = "/api/v1/integrations/connections";
    private const string Scope = "integrations.install";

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
            using var response = await Send(request.Method, request.Path, body: request.Method == HttpMethod.Put ? "invalid sensitive input" : null, scope: Scope);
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
            using var anon = await Send(request.Method, request.Path, anonymous: true);
            Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
            Assert.Equal("no-store", anon.Headers.CacheControl?.ToString());
            using var noScope = await Send(request.Method, request.Path);
            await Problem(noScope, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
            using var member = await Send(request.Method, request.Path, subject: "agent", scope: Scope);
            await Problem(member, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
            using var foreign = await Send(request.Method, request.Path, subject: "other", selected: other.ToString(), scope: Scope);
            await Problem(foreign, HttpStatusCode.NotFound, "NOT_FOUND");
        }
    }

    [Fact]
    public async Task InvalidRouteIdentifiersAreRejectedSafely()
    {
        using var created = await Send(HttpMethod.Post, Root, """{"name":"Connection","baseUrl":"https://example.test"}""", scope: Scope);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = body.RootElement.GetProperty("id").GetGuid();
        using var invalidSlot = await Send(HttpMethod.Delete, $"{Root}/{id}/credentials/not-a-slot", scope: Scope);
        await Problem(invalidSlot, HttpStatusCode.BadRequest, "REQUEST_INVALID");
        using var invalidOperation = await Send(HttpMethod.Get, $"{Root}/{id}/credential-operations/not-a-uuid", scope: Scope);
        await Problem(invalidOperation, HttpStatusCode.BadRequest, "REQUEST_INVALID");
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
