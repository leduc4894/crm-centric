using System.Net;
using System.Text.Json;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectEventCatalogTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task Catalog_storage_is_tenant_scoped_and_version_is_unique_per_connection()
    {
        using var response = await Send(HttpMethod.Post, "/api/v1/integrations/connections",
            "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: "integrations.install");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var connection = json.RootElement.GetProperty("id").GetGuid();
        await using var dbConnection = new NpgsqlConnection(db.MigrationConnectionString);
        await dbConnection.OpenAsync();
        await using (var tx = await dbConnection.BeginTransactionAsync())
        {
            await SetTenant(dbConnection, tx, tenant);
            await Insert(dbConnection, tx, tenant, connection);
            await tx.CommitAsync();
        }
        await using (var tx = await dbConnection.BeginTransactionAsync())
        {
            await SetTenant(dbConnection, tx, tenant);
            var ex = await Assert.ThrowsAsync<PostgresException>(() => Insert(dbConnection, tx, tenant, connection));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, ex.SqlState);
        }
        await using (var tx = await dbConnection.BeginTransactionAsync())
        {
            await SetTenant(dbConnection, tx, other);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM integration.direct_event_catalog", dbConnection, tx);
            Assert.Equal(0L, await count.ExecuteScalarAsync());
        }
        await using (var tx = await dbConnection.BeginTransactionAsync())
        {
            await SetTenant(dbConnection, tx, tenant);
            await using var update = new NpgsqlCommand("UPDATE integration.direct_event_catalog SET event_type='changed'", dbConnection, tx);
            var immutable = await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteNonQueryAsync());
            Assert.Equal("DIRECT_EVENT_CATALOG_IMMUTABLE", immutable.MessageText);
        }
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString);
        await app.OpenAsync();
        await using var denied = new NpgsqlCommand("SELECT count(*) FROM integration.direct_event_catalog", app);
        var privilege = await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, privilege.SqlState);
    }

    [Fact]
    public async Task Catalog_route_requires_admin_and_preserves_tenant_and_immutable_version()
    {
        using var created = await Send(HttpMethod.Post, "/api/v1/integrations/connections",
            "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: "integrations.install");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        var catalogPath = $"/api/v1/integrations/connections/{id:D}/event-catalog";
        var path = catalogPath + "/1";
        const string body = "{\"source\":\"lms\",\"type\":\"registered\",\"schemaVersion\":1,\"emailPointer\":\"/email\",\"dataSchema\":{\"type\":\"object\"}}";
        using var missing = await Send(HttpMethod.Put, path, body, scope: "integrations.install");
        await Problem(missing, HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED");
        using var admitted = await Send(HttpMethod.Put, path, body, match: ["\"v1\""], scope: "integrations.install");
        Assert.Equal(HttpStatusCode.Created, admitted.StatusCode);
        Assert.Equal("\"v2\"", admitted.Headers.ETag?.ToString());
        using var stale = await Send(HttpMethod.Put, catalogPath + "/2", body.Replace("\"schemaVersion\":1", "\"schemaVersion\":2"), match: ["\"v1\""], scope: "integrations.install");
        await Problem(stale, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
        using var read = await Send(HttpMethod.Get, path, scope: "integrations.install");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var conflict = await Send(HttpMethod.Put, path, body.Replace("registered", "changed"), match: ["\"v2\""], scope: "integrations.install");
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var foreign = await Send(HttpMethod.Get, path, subject: "other", selected: other.ToString(), scope: "integrations.install");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var noScope = await Send(HttpMethod.Put, path, body);
        Assert.Equal(HttpStatusCode.Forbidden, noScope.StatusCode);
        using var malformed = await Send(HttpMethod.Put, catalogPath + "/2", body.Replace("\"schemaVersion\":1", "\"schemaVersion\":2").Replace("/email", "email"), match: ["\"v2\""], scope: "integrations.install");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    [Fact]
    public async Task Database_role_validation_rejects_catalog_without_forced_rls()
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        await using (var change = new NpgsqlCommand("ALTER TABLE integration.direct_event_catalog NO FORCE ROW LEVEL SECURITY", owner))
            await change.ExecuteNonQueryAsync();
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, CancellationToken.None, requireContactSchema: true));
        }
        finally
        {
            await using var reset = new NpgsqlCommand("ALTER TABLE integration.direct_event_catalog FORCE ROW LEVEL SECURITY", owner);
            await reset.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Concurrent_catalog_writes_with_same_connection_version_have_one_winner()
    {
        using var created = await Send(HttpMethod.Post, "/api/v1/integrations/connections", "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: "integrations.install");
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        var path = $"/api/v1/integrations/connections/{id:D}/event-catalog/";
        var replies = await Task.WhenAll(Enumerable.Range(1, 2).Select(version => Send(HttpMethod.Put, path + version,
            $"{{\"source\":\"lms\",\"type\":\"registered\",\"schemaVersion\":{version},\"emailPointer\":\"/email\",\"dataSchema\":{{\"type\":\"object\"}}}}",
            match: ["\"v1\""], scope: "integrations.install")));
        try
        {
            Assert.Single(replies, response => response.StatusCode == HttpStatusCode.Created);
            Assert.Single(replies, response => response.StatusCode == HttpStatusCode.PreconditionFailed);
            Assert.Equal(1, await Count("integration.direct_event_catalog", tenant));
        }
        finally { foreach (var response in replies) response.Dispose(); }
    }

    [Fact]
    public async Task Catalog_audit_failure_rolls_back_entry_and_connection_version()
    {
        using var created = await Send(HttpMethod.Post, "/api/v1/integrations/connections", "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: "integrations.install");
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();
            await using var reject = new NpgsqlCommand("ALTER TABLE audit.entries ADD CHECK(action <> 'connection.event_catalog_created')", owner);
            await reject.ExecuteNonQueryAsync();
        }
        var path = $"/api/v1/integrations/connections/{id:D}";
        using var failed = await Send(HttpMethod.Put, path + "/event-catalog/1", "{\"source\":\"lms\",\"type\":\"registered\",\"schemaVersion\":1,\"emailPointer\":\"/email\",\"dataSchema\":{\"type\":\"object\"}}", match: ["\"v1\""], scope: "integrations.install");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal(0, await Count("integration.direct_event_catalog", tenant));
        using var read = await Send(HttpMethod.Get, path, scope: "integrations.install");
        Assert.Equal("\"v1\"", read.Headers.ETag?.ToString());
    }

    private static async Task SetTenant(NpgsqlConnection connection, NpgsqlTransaction tx, Guid tenant)
    {
        await using var cmd = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", connection, tx);
        cmd.Parameters.AddWithValue(tenant.ToString());
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task Insert(NpgsqlConnection connection, NpgsqlTransaction tx, Guid tenant, Guid directConnection)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema)
            VALUES($1,$2,1,'lms','registered','/email','{"type":"object"}'::jsonb)
            """, connection, tx);
        cmd.Parameters.AddWithValue(tenant);
        cmd.Parameters.AddWithValue(directConnection);
        await cmd.ExecuteNonQueryAsync();
    }
}
