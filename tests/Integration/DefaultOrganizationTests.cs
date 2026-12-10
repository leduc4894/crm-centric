using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Integration.Fixtures;
using Npgsql;
using Microsoft.Extensions.Configuration;
using Platform.Api.Identity;
using Xunit;

namespace Integration;

public sealed class DefaultOrganizationTests
{
    private const string Canonical = "abcdef01-2345-6789-abcd-ef0123456789";

    private static IConfiguration Config(string? value) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            value is null ? [] : new Dictionary<string, string?> { ["DefaultOrganization:TenantId"] = value }).Build();

    [Fact]
    public void Parse_accepts_canonical_nonzero_id() =>
        Assert.Equal(Guid.Parse(Canonical), DefaultOrganizationOptions.Parse(Config(Canonical)));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("ABCDEF01-2345-6789-ABCD-EF0123456789")]
    [InlineData("{" + Canonical + "}")]
    [InlineData(" " + Canonical)]
    [InlineData(Canonical + " ")]
    [InlineData("not-a-guid")]
    public void Parse_rejects_invalid_configuration_without_echoing_value(string? value)
    {
        var error = Assert.Throws<ArgumentException>(() => DefaultOrganizationOptions.Parse(Config(value)));
        Assert.Equal("DEFAULT_ORGANIZATION_CONFIGURATION_INVALID", error.Message);
    }
}

public sealed class DefaultOrganizationTestsHttp : DefinitionEndpointFixture
{
    private const string Path = "/api/v1/organization/default";
    private ApiFactory Host(string? configured) => new(new Dictionary<string, string?> {
        ["ConnectionStrings:Platform"] = new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString) { MaxPoolSize = 1 }.ConnectionString,
        ["DefaultOrganization:TenantId"] = configured,
        ["Oidc:Issuer"] = Issuer,
        ["Oidc:MetadataAddress"] = new Uri(issuer.Issuer, ".well-known/openid-configuration").AbsoluteUri
    });

    private async Task<HttpResponseMessage> Lookup(HttpClient client, string? subject = "owner", string audience = "crm-api",
        string payloadType = "Bearer")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        if (subject != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.IssueToken(new() { Subject = subject, Audience = audience, PayloadType = payloadType }));
        request.Headers.Add("X-Tenant-Id", other.ToString());
        request.Content = JsonContent.Create(new { tenant_id = other });
        return await client.SendAsync(request);
    }

    private static async Task Error(HttpResponseMessage response, HttpStatusCode status, string reason)
    {
        Assert.True(response.Headers.CacheControl?.NoStore);
        await Problem(response, status, reason);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(new[] { "correlationId", "reasonToken", "status", "title", "type" },
            doc.RootElement.EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public async Task Resolves_configured_tenant_beyond_first_page_only_for_verified_active_members()
    {
        await using var c = new NpgsqlConnection(db.AdminConnectionString);
        await c.OpenAsync();
        await using var seed = new NpgsqlCommand("""
            WITH added AS (INSERT INTO platform.tenants SELECT lpad(to_hex(i),32,'0')::uuid,'Earlier','active',now()
                FROM generate_series(1,25) i RETURNING id)
            INSERT INTO platform.memberships SELECT id,gen_random_uuid(),@iss,'owner','owner','active',1 FROM added;
            INSERT INTO platform.memberships VALUES (@t,gen_random_uuid(),@iss,'unverified','admin','active',1);
            """, c);
        seed.Parameters.AddWithValue("iss", Issuer);
        seed.Parameters.AddWithValue("t", tenant);
        await seed.ExecuteNonQueryAsync();
        await using var host = Host(tenant.ToString());
        using var client = host.CreateClient();
        foreach (var role in new[] { "owner", "admin", "agent", "operator" })
        {
            using var response = await Lookup(client, role);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(new[] { "id", "name", "status" }, body.RootElement.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal(tenant, body.RootElement.GetProperty("id").GetGuid());
            Assert.Equal("A", body.RootElement.GetProperty("name").GetString());
            Assert.Equal("active", body.RootElement.GetProperty("status").GetString());
        }
        foreach (var subject in new[] { "unverified", "other", "revoked" })
        {
            using var denied = await Lookup(client, subject);
            await Error(denied, HttpStatusCode.Forbidden, "TENANT_ACCESS_DENIED");
        }
        using var anon = await Lookup(client, null);
        await Error(anon, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED");
        using var wrong = await Lookup(client, audience: "another-api");
        await Error(wrong, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED");
        using var identityToken = await Lookup(client, payloadType: "ID");
        await Error(identityToken, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED");
        await using var suspend = new NpgsqlCommand("UPDATE platform.tenants SET status='suspended' WHERE id=@t", c);
        suspend.Parameters.AddWithValue("t", tenant);
        await suspend.ExecuteNonQueryAsync();
        using var suspended = await Lookup(client);
        await Error(suspended, HttpStatusCode.Forbidden, "TENANT_ACCESS_DENIED");
    }

    [Fact]
    public async Task Configuration_absence_and_store_outage_have_distinct_failures()
    {
        foreach (var invalid in new[] { null, "malformed", Guid.Empty.ToString() })
        {
            await using var host = Host(invalid);
            using var client = host.CreateClient();
            using var response = await Lookup(client);
            await Error(response, HttpStatusCode.ServiceUnavailable, "DEFAULT_ORGANIZATION_CONFIGURATION_INVALID");
        }
        await using var missing = Host(Guid.NewGuid().ToString());
        using var http = missing.CreateClient();
        using var absent = await Lookup(http);
        await Error(absent, HttpStatusCode.Forbidden, "TENANT_ACCESS_DENIED");
        await db.Container.StopAsync();
        using var outage = await Lookup(http);
        await Error(outage, HttpStatusCode.ServiceUnavailable, "IDENTITY_STORE_UNAVAILABLE");
    }

    [Fact]
    public async Task Lookup_waiting_for_revocation_observes_commit_and_contacts_deny_access()
    {
        await using var host = Host(tenant.ToString());
        using var client = host.CreateClient();
        await using var c = new NpgsqlConnection(db.AdminConnectionString);
        await c.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using var revoke = new NpgsqlCommand("UPDATE platform.memberships SET status='inactive' WHERE tenant_id=@t AND subject='agent'", c, tx);
        revoke.Parameters.AddWithValue("t", tenant);
        Assert.Equal(1, await revoke.ExecuteNonQueryAsync());
        var pending = Lookup(client, "agent");
        await using var monitor = new NpgsqlConnection(db.AdminConnectionString);
        await monitor.OpenAsync();
        await using var waiting = new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE usename=@role AND @pid=ANY(pg_blocking_pids(pid)))", monitor);
        waiting.Parameters.AddWithValue("role", db.ApplicationRole);
        waiting.Parameters.AddWithValue("pid", c.ProcessID);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (await waiting.ExecuteScalarAsync(deadline.Token) is not true)
        {
            Assert.False(pending.IsCompleted);
            await Task.Delay(25, deadline.Token);
        }
        await tx.CommitAsync();
        using var denied = await pending;
        await Error(denied, HttpStatusCode.Forbidden, "TENANT_ACCESS_DENIED");
        using var contacts = await Send(HttpMethod.Get, "/api/v1/contacts", subject: "agent");
        await Problem(contacts, HttpStatusCode.Forbidden, "TENANT_ACCESS_DENIED");
    }
}
