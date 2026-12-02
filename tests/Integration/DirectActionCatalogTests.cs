using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class DirectActionCatalogTests() : DefinitionEndpointFixture(durableCommits: true, enableDirectConnectionLifecycle: true)
{
    private const string Scope = "integrations.install";
    private const string BasePath = "/api/v1/integrations/connections";
    private const string Body = "{\"method\":\"POST\",\"path\":\"/api/enroll\",\"schemaVersion\":1,\"emailPointer\":\"/email\",\"inputSchema\":{\"type\":\"object\"},\"outputSchema\":{\"type\":\"object\"}}";

    [Fact]
    public async Task Action_catalog_is_admin_tenant_scoped_immutable_and_rejects_unsafe_definitions()
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: Scope);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        var path = $"{BasePath}/{id:D}/action-catalog/1";
        using var missing = await Send(HttpMethod.Put, path, Body, scope: Scope);
        await Problem(missing, HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED");
        using var saved = await Send(HttpMethod.Put, path, Body, match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        Assert.Equal("\"v2\"", saved.Headers.ETag?.ToString());
        using var stale = await Send(HttpMethod.Put, path[..^1] + "2", Body.Replace("\"schemaVersion\":1", "\"schemaVersion\":2"), match: ["\"v1\""], scope: Scope);
        await Problem(stale, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
        using var read = await Send(HttpMethod.Get, path, scope: Scope);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var conflict = await Send(HttpMethod.Put, path, Body.Replace("/api/enroll", "/api/other"), match: ["\"v2\""], scope: Scope);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var foreign = await Send(HttpMethod.Get, path, subject: "other", selected: other.ToString(), scope: Scope);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var noScope = await Send(HttpMethod.Put, path, Body);
        Assert.Equal(HttpStatusCode.Forbidden, noScope.StatusCode);
        using var notAdmin = await Send(HttpMethod.Put, path, Body, subject: "agent", scope: Scope);
        Assert.Equal(HttpStatusCode.Forbidden, notAdmin.StatusCode);
        foreach (var unsafePath in new[] { "https://evil.example", "//evil", "/api/../secret", "/api%2fsecret", "/api?key=x", "/api#fragment", "/api\\\\secret" })
        {
            var badBody = Body.Replace("/api/enroll", unsafePath).Replace("\"schemaVersion\":1", "\"schemaVersion\":2");
            using var bad = await Send(HttpMethod.Put, path[..^1] + "2", badBody, match: ["\"v2\""], scope: Scope);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }
        var remote = Body.Replace("{\"type\":\"object\"}", "{\"$ref\":\"https://evil.example/schema\"}").Replace("\"schemaVersion\":1", "\"schemaVersion\":2");
        using var badSchema = await Send(HttpMethod.Put, path[..^1] + "2", remote, match: ["\"v2\""], scope: Scope);
        Assert.Equal(HttpStatusCode.BadRequest, badSchema.StatusCode);
    }
    [Fact]
    public async Task Outbound_action_and_credential_can_activate_without_module_or_inbound_key()
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: Scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        var path = $"{BasePath}/{id:D}";
        using var saved = await Send(HttpMethod.Put, path + "/action-catalog/1", Body, match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync(); await using var tx = await owner.BeginTransactionAsync();
            await using (var setting = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", owner, tx))
            { setting.Parameters.AddWithValue(tenant.ToString()); await setting.ExecuteNonQueryAsync(); }
            var operation = Guid.NewGuid();
            await using (var seed = new NpgsqlCommand("INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,$4,$5,'owner','outbound-api-key',$6,2,'published')", owner, tx))
            {
                seed.Parameters.AddWithValue(tenant); seed.Parameters.AddWithValue(id); seed.Parameters.AddWithValue(operation);
                seed.Parameters.AddWithValue(Guid.NewGuid()); seed.Parameters.AddWithValue(Issuer); seed.Parameters.AddWithValue(new byte[32]); await seed.ExecuteNonQueryAsync();
            }
            await using (var binding = new NpgsqlCommand("INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')", owner, tx))
            { binding.Parameters.AddWithValue(tenant); binding.Parameters.AddWithValue(id); binding.Parameters.AddWithValue(operation); await binding.ExecuteNonQueryAsync(); }
            await tx.CommitAsync();
        }
        using var active = await Send(HttpMethod.Post, path + "/activate", match: ["\"v2\""], scope: Scope);
        Assert.Equal(HttpStatusCode.OK, active.StatusCode);
        Assert.Equal("\"v3\"", active.Headers.ETag?.ToString());
        using var blocked = await Send(HttpMethod.Put, path + "/action-catalog/2", Body.Replace("\"schemaVersion\":1", "\"schemaVersion\":2"), match: ["\"v3\""], scope: Scope);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal(0, await Count("crm.contacts", tenant));
    }

    [Fact]
    public async Task Audit_failure_rolls_back_action_and_version()
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: Scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();
            await using var reject = new NpgsqlCommand("ALTER TABLE audit.entries ADD CHECK(action <> 'connection.action_catalog_created')", owner);
            await reject.ExecuteNonQueryAsync();
        }
        var path = $"{BasePath}/{id:D}";
        using var failed = await Send(HttpMethod.Put, path + "/action-catalog/1", Body, match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal(0, await Count("integration.direct_action_catalog", tenant));
        using var read = await Send(HttpMethod.Get, path, scope: Scope);
        Assert.Equal("\"v1\"", read.Headers.ETag?.ToString());
    }

}
