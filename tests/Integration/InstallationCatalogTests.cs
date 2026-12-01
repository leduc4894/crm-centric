using Integration.Fixtures;
using Platform.Infrastructure.Integrations;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class InstallationCatalogTests
{
    [Fact]
    public async Task CatalogIsTenantScopedAndSnapshotImmutable()
    {
        var db = new PostgresFixture(durableCommits: true);
        await db.InitializeAsync();
        try
        {
            await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
            await owner.OpenAsync();
            await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
                p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
            await context.Database.MigrateAsync();
            await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
            var tenant = Guid.NewGuid();
            var installation = Guid.NewGuid();
            await Query(owner, "SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','correlation')", tenant);
            await Query(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
            await Query(owner, "INSERT INTO integration.installations(tenant_id,id) VALUES($1,$2)", tenant, installation);
            byte[] manifest = """{"moduleId":"demo.module","permissions":["read","write"],"events":[{"type":"demo.view.v1","requiredScopes":["read"]},{"type":"demo.edit.v1","requiredScopes":["write"]}]}"""u8.ToArray();
            await Query(owner, "INSERT INTO integration.manifest_snapshots(tenant_id,installation_id,manifest) VALUES($1,$2,$3)", tenant, installation, manifest);
            await using var app = new NpgsqlConnection(db.ApplicationConnectionString);
            await app.OpenAsync();
            await Query(owner, "INSERT INTO platform.staff_bindings VALUES('issuer','subject','active','fixture')");
            var hash = System.Security.Cryptography.SHA256.HashData(manifest);
            await Query(owner, "UPDATE integration.installations SET state='pending_approval',candidate_hash=$1 WHERE tenant_id=$2 AND id=$3", hash, tenant, installation);
            await Query(app, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
            await using var dataSource = NpgsqlDataSource.Create(db.ApplicationConnectionString);
            var store = new InstallationStore(dataSource);
            Task<string> Approve(string[] scopes) => store.ApproveAsync(tenant, installation, hash, 1, scopes,
                "issuer", "subject", Guid.NewGuid(), default);
            Assert.Equal("INSTALLATION_SCOPE_DENIED", await Approve(["admin"]));
            var race = await Task.WhenAll(Approve(["read"]), Approve(["read"]));
            Assert.Contains("INSTALLATION_APPROVED", race);
            Assert.Contains("INSTALLATION_STALE", race);
            Assert.Equal(new[] { "read" }, (string[])(await Query(owner,
                "SELECT granted_scopes FROM integration.installations WHERE tenant_id=$1 AND id=$2", tenant, installation))!);
            Task<object?> Catalog() => Query(app, "SELECT descriptor->>'type' FROM platform.catalog_descriptors($1,$2,'issuer','subject')",
                tenant, installation);
            await Query(owner, "UPDATE integration.installations SET state='active' WHERE tenant_id=$1 AND id=$2", tenant, installation);
            Assert.Equal("demo.view.v1", await Catalog());
            Assert.Equal(1L, await Query(app, "SELECT count(*) FROM platform.catalog_descriptors($1,$2,'issuer','subject')", tenant, installation));
            await Query(owner, "UPDATE integration.installations SET state='disabled' WHERE tenant_id=$1 AND id=$2", tenant, installation);
            Assert.Null(await Catalog());
            await Query(owner, "SELECT set_config('crm.tenant_id',$1,false)", Guid.NewGuid().ToString());
            Assert.Equal(0L, await Query(owner, "SELECT count(*) FROM integration.manifest_snapshots"));
            await Query(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
            Assert.Equal(manifest, (byte[]) (await Query(owner, "SELECT manifest FROM integration.manifest_snapshots"))!);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => Query(app, "DELETE FROM integration.manifest_snapshots"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }
        finally
        {
            await db.DisposeAsync();
        }
    }

    private static async Task<object?> Query(NpgsqlConnection connection, string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return await command.ExecuteScalarAsync();
    }
}
