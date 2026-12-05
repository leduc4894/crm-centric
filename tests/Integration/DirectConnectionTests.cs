using Integration.Fixtures;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.Infrastructure.Persistence;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class DirectConnectionTests() : DefinitionEndpointFixture(durableCommits: true)
{
    private const string Path = "/api/v1/integrations/connections";
    private const string Scope = "integrations.install";
    private const string Body = """{"name":"Trading","baseUrl":"https://api.example.test"}""";

    [Fact]
    public async Task ListIsTenantScopedPaginatedAndContainsOnlyMetadata()
    {
        for (var i = 0; i < 3; i++)
        {
            using var created = await Send(HttpMethod.Post, Path, Body, scope: Scope);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }
        using var foreignCreated = await Send(HttpMethod.Post, Path, Body, subject: "other", selected: other.ToString(), scope: Scope);
        Assert.Equal(HttpStatusCode.Created, foreignCreated.StatusCode);
        var ids = new HashSet<Guid>(); string? cursor = null;
        do
        {
            using var page = await Send(HttpMethod.Get, Path + "?limit=1" + (cursor is null ? "" : "&cursor=" + cursor), subject: "agent", scope: Scope);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            using var json = JsonDocument.Parse(await page.Content.ReadAsStringAsync());
            var items = json.RootElement.GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            var item = items[0];
            Assert.Equal(new[] { "baseUrl", "id", "name", "state", "version" }, item.EnumerateObject().Select(p => p.Name).Order().ToArray());
            Assert.True(ids.Add(item.GetProperty("id").GetGuid()));
            cursor = json.RootElement.GetProperty("nextCursor").GetString();
        } while (cursor is not null);
        Assert.Equal(3, ids.Count);
        using var foreign = await Send(HttpMethod.Get, Path, subject: "other", selected: other.ToString(), scope: Scope);
        using var foreignJson = JsonDocument.Parse(await foreign.Content.ReadAsStringAsync());
        Assert.DoesNotContain(foreignJson.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid(), ids);
        using var inactive = await Send(HttpMethod.Get, Path, subject: "revoked", scope: Scope);
        await Problem(inactive, HttpStatusCode.Forbidden, "TENANT_ACCESS_DENIED");
        using var noScope = await Send(HttpMethod.Get, Path);
        await Problem(noScope, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
        foreach (var query in new[] { "?limit=0", "?limit=101", "?cursor=invalid" })
        {
            using var bad = await Send(HttpMethod.Get, Path + query, scope: Scope);
            await Problem(bad, HttpStatusCode.BadRequest, "REQUEST_INVALID");
        }
    }


    [Fact]
    public async Task CreateAndReadAuditedDraftWithoutDialingDestination()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = $"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/api";
        using var created = await Send(HttpMethod.Post, Path, JsonSerializer.Serialize(new { name = "Trading", baseUrl = url }), scope: Scope);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("id").GetGuid();
        Assert.Equal("draft", doc.RootElement.GetProperty("state").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("version").GetInt64());
        Assert.Equal(url, doc.RootElement.GetProperty("baseUrl").GetString());
        var location = $"{Path}/{id:D}";
        Assert.Equal(location, created.Headers.Location?.ToString());
        Assert.NotNull(created.Headers.ETag);
        using var read = await Send(HttpMethod.Get, location, subject: "agent", scope: Scope);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(created.Headers.ETag, read.Headers.ETag);
        Assert.Equal(await created.Content.ReadAsStringAsync(), await read.Content.ReadAsStringAsync());
        using var foreign = await Send(HttpMethod.Get, location, subject: "other", selected: other.ToString(), scope: Scope);
        await Problem(foreign, HttpStatusCode.NotFound, "NOT_FOUND");
        using var inactive = await Send(HttpMethod.Get, location, subject: "revoked", scope: Scope);
        await Problem(inactive, HttpStatusCode.Forbidden, "TENANT_ACCESS_DENIED");
        Assert.False(listener.Pending());
        await using var c = new NpgsqlConnection(db.MigrationConnectionString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND actor_issuer=$3 AND actor_subject='owner' AND action='connection.created' AND correlation_id=$4", c);
        foreach (var arg in new object[]{tenant,id,Issuer,created.Headers.GetValues("X-Correlation-Id").Single()})
            cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
        Assert.Equal(1L, await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task AdmissionRejectsMissingAuthorityAndInvalidBodies()
    {
        using var unauth = await Send(HttpMethod.Post, Path, Body, anonymous: true);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        foreach (var (subject,scope) in new[]{("owner",(string?)null),("agent",Scope)})
        {
            using var denied = await Send(HttpMethod.Post, Path, Body, subject, scope: scope);
            await Problem(denied,HttpStatusCode.Forbidden,"INSUFFICIENT_SCOPE");
        }
        foreach (var body in new[]{Body.Replace("Trading","Trading\",\"tenantId\":\"forged"),Body.Replace("https://","http://"),Body.Replace("Trading","Trading\",\"secret\":\"example")})
        {
            using var invalid = await Send(HttpMethod.Post, Path, body, scope: Scope);
            await Problem(invalid,HttpStatusCode.BadRequest,"REQUEST_INVALID");
        }
        Assert.Equal(0, await Count("integration.direct_connections",tenant));
    }

    [Fact]
    public async Task ApplicationRoleCannotModifyDraftsAndRollbackPreservesThem()
    {
        using var draft = await Send(HttpMethod.Post, Path, Body, scope: Scope);
        Assert.Equal(HttpStatusCode.Created, draft.StatusCode);
        using var absentScope = await Send(HttpMethod.Get, draft.Headers.Location!.ToString());
        await Problem(absentScope, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString);
        await app.OpenAsync();
        await using var denied = new NpgsqlCommand("UPDATE integration.direct_connections SET name='changed'", app);
        var error = await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);

        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options;
        await using var context = new PlatformDbContext(options);
        var applied = (await context.Database.GetAppliedMigrationsAsync()).ToArray();
        var connectionIndex = Array.IndexOf(applied, "20261201049000_DirectConnections");
        Assert.True(connectionIndex > 0);
        var rollback = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync(applied[connectionIndex - 1]));
        Assert.Equal("P0001", rollback.SqlState);
        Assert.Equal("DIRECT_ACTION_LIST_ROLLBACK_UNSAFE", rollback.MessageText);
        Assert.Equal(1, await Count("integration.direct_connections", tenant));
    }



    [Fact]
    public async Task AuditFailureRollsBackTheDraft()
    {
        await using var c = new NpgsqlConnection(db.MigrationConnectionString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("ALTER TABLE audit.entries ADD CHECK(action <> 'connection.created')", c);
        await cmd.ExecuteNonQueryAsync();
        using var response = await Send(HttpMethod.Post,Path,Body,scope: Scope);
        await Problem(response,HttpStatusCode.ServiceUnavailable,"DIRECT_CONNECTION_UNAVAILABLE");
        Assert.Equal(0,await Count("integration.direct_connections",tenant));
    }
}

public sealed class HistoricalListMigrationRollbackAndUpgradePreserveConnections() : DefinitionEndpointFixture(durableCommits: true, initialMigration: "20261201062000_DirectConnectionList")
{
    private const string Path = "/api/v1/integrations/connections";
    private const string Scope = "integrations.install";
    private const string Body = """{"name":"Trading","baseUrl":"https://api.example.test"}""";

    [Fact]
    public async Task ListMigrationRollbackAndUpgradePreserveConnections()
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options;
        await using var context = new PlatformDbContext(options);
        await using (var auth = new NpgsqlCommand($"GRANT SELECT ON platform.memberships TO {PostgresFixture.Quote(db.ApplicationRole)}; GRANT EXECUTE ON FUNCTION platform.lock_verified_staff(text,text), platform.lock_active_membership(text,text,uuid) TO {PostgresFixture.Quote(db.ApplicationRole)}", owner)) await auth.ExecuteNonQueryAsync();
        var migrator = context.GetService<IMigrator>();
        // Create the fixture before subscription revision backfill exists; later
        // migrations deliberately refuse to roll back across retained revisions.

        using var created = await Send(HttpMethod.Post, Path, Body, scope: Scope);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await migrator.MigrateAsync("20261201061000_DirectProbeRevocationFence");
        Assert.Equal(1, await Count("integration.direct_connections", tenant));
        await migrator.MigrateAsync();
        await DatabaseRoleGrants.ApplyAsync(owner, new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString).Username!, CancellationToken.None);
        using var list = await Send(HttpMethod.Get, Path, scope: Scope);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var json = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.Single(json.RootElement.GetProperty("items").EnumerateArray());
    }

}

public sealed class HistoricalDirect_connection_migration_rejects_rollback_with_a_retained_draft() : DefinitionEndpointFixture(durableCommits: true, initialMigration: "20261201050000_DirectConnectionMemberReads")
{
    private const string Path = "/api/v1/integrations/connections";
    private const string Scope = "integrations.install";
    private const string Body = """{"name":"Trading","baseUrl":"https://api.example.test"}""";

    [Fact]
    public async Task Direct_connection_migration_rejects_rollback_with_a_retained_draft()
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options;
        await using var context = new PlatformDbContext(options);
        await using (var auth = new NpgsqlCommand($"GRANT SELECT ON platform.memberships TO {PostgresFixture.Quote(db.ApplicationRole)}; GRANT EXECUTE ON FUNCTION platform.lock_verified_staff(text,text), platform.lock_active_membership(text,text,uuid) TO {PostgresFixture.Quote(db.ApplicationRole)}", owner)) await auth.ExecuteNonQueryAsync();
        var migrator = context.GetService<IMigrator>();
        // Keep later revision fences out of this test so it reaches the 490 fence.

        using var draft = await Send(HttpMethod.Post, Path, Body, scope: Scope);
        Assert.Equal(HttpStatusCode.Created, draft.StatusCode);
        var applied = (await context.Database.GetAppliedMigrationsAsync()).ToArray();
        var index = Array.IndexOf(applied, "20261201049000_DirectConnections"); Assert.True(index > 0);
        var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(applied[index - 1]));
        Assert.Equal("DIRECT_CONNECTION_ROLLBACK_UNSAFE", error.MessageText);
        Assert.Equal(1, await Count("integration.direct_connections", tenant));
    }

}

public sealed class HistoricalUpgradePreservesExistingDraftAndAddsVerifiedMemberReadAccess() : DefinitionEndpointFixture(durableCommits: true, initialMigration: "20261201049000_DirectConnections")
{
    private const string Path = "/api/v1/integrations/connections";
    private const string Scope = "integrations.install";
    private const string Body = """{"name":"Trading","baseUrl":"https://api.example.test"}""";

    [Fact]
    public async Task UpgradePreservesExistingDraftAndAddsVerifiedMemberReadAccess()
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options;
        await using var context = new PlatformDbContext(options);
        await using (var auth = new NpgsqlCommand($"GRANT SELECT ON platform.memberships TO {PostgresFixture.Quote(db.ApplicationRole)}; GRANT EXECUTE ON FUNCTION platform.lock_verified_staff(text,text), platform.lock_active_membership(text,text,uuid) TO {PostgresFixture.Quote(db.ApplicationRole)}", owner)) await auth.ExecuteNonQueryAsync();
        var migrator = context.GetService<IMigrator>();

        await using (var grant = new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION platform.read_direct_connection(uuid,uuid,text,text) TO {PostgresFixture.Quote(db.ApplicationRole)}", owner)) await grant.ExecuteNonQueryAsync();
        using var draft = await Send(HttpMethod.Post, Path, Body, scope: Scope);
        Assert.Equal(HttpStatusCode.Created, draft.StatusCode);
        var location = draft.Headers.Location!.ToString();
        using var before = await Send(HttpMethod.Get, location, subject: "agent", scope: Scope);
        await Problem(before, HttpStatusCode.ServiceUnavailable, "DIRECT_CONNECTION_UNAVAILABLE");
        // Exercise only the member-read migration: later subscription migrations
        // deliberately refuse rollback once this draft has a revision row.
        await migrator.MigrateAsync("20261201050000_DirectConnectionMemberReads");
        using var after = await Send(HttpMethod.Get, location, subject: "agent", scope: Scope);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal(await draft.Content.ReadAsStringAsync(), await after.Content.ReadAsStringAsync());
        using var denied = await Send(HttpMethod.Post, Path, Body, subject: "agent", scope: Scope);
        await Problem(denied, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
        await migrator.MigrateAsync("20261201049000_DirectConnections");
        using var reverted = await Send(HttpMethod.Get, location, subject: "agent", scope: Scope);
        await Problem(reverted, HttpStatusCode.ServiceUnavailable, "DIRECT_CONNECTION_UNAVAILABLE");
        Assert.Equal(1, await Count("integration.direct_connections", tenant));
    }

}
