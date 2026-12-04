using System.Net;
using System.Text.Json;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectInboxStorageTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task Inbox_and_destination_are_atomic_tenant_scoped_and_ciphertext_only()
    {
        using var response = await Send(HttpMethod.Post, "/api/v1/integrations/connections",
            "{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}", scope: "integrations.install");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var connection = json.RootElement.GetProperty("id").GetGuid();
        var inbox = Guid.NewGuid(); var workflow = Guid.NewGuid();
        var identity = Enumerable.Repeat((byte)1, 32).ToArray(); var hash = Enumerable.Repeat((byte)2, 32).ToArray();
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        await using (var transaction = await owner.BeginTransactionAsync())
        {
            await SetTenant(owner, transaction, tenant);
            await using var insert = new NpgsqlCommand("""
                INSERT INTO integration.direct_event_inbox (tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision)
                  VALUES ($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1);
                """, owner, transaction);
            foreach (var value in new object[] {tenant, inbox, connection, identity, hash}) insert.Parameters.AddWithValue(value);
            await insert.ExecuteNonQueryAsync();
            await using var work = new NpgsqlCommand("INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES ($1,$2,$3,1)", owner, transaction);
            foreach (var value in new object[] {tenant, inbox, workflow}) work.Parameters.AddWithValue(value);
            await work.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }
        await using (var transaction = await owner.BeginTransactionAsync())
        {
            await SetTenant(owner, transaction, other);
            await using var query = new NpgsqlCommand("SELECT (SELECT count(*) FROM integration.direct_event_inbox), (SELECT count(*) FROM integration.direct_event_work)", owner, transaction);
            await using var reader = await query.ExecuteReaderAsync(); Assert.True(await reader.ReadAsync()); Assert.Equal(0L, reader.GetInt64(0)); Assert.Equal(0L, reader.GetInt64(1));
        }
        await using (var transaction = await owner.BeginTransactionAsync())
        {
            await SetTenant(owner, transaction, tenant);
            await using var duplicate = new NpgsqlCommand("INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES ($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1)", owner, transaction);
            foreach (var value in new object[] {tenant, Guid.NewGuid(), connection, identity, hash}) duplicate.Parameters.AddWithValue(value);
            var failure = await Assert.ThrowsAsync<PostgresException>(() => duplicate.ExecuteNonQueryAsync()); Assert.Equal(PostgresErrorCodes.UniqueViolation, failure.SqlState);
        }
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        await using var denied = new NpgsqlCommand("SELECT count(*) FROM integration.direct_event_inbox", app);
        var privilege = await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync()); Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, privilege.SqlState);
    }

    [Fact]
    public async Task Inserting_inbox_and_failed_work_rolls_back_inbox()
    {
        using var response = await Send(HttpMethod.Post, "/api/v1/integrations/connections", "{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}", scope: "integrations.install");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()); var connection = json.RootElement.GetProperty("id").GetGuid(); var inbox = Guid.NewGuid();
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        await using (var transaction = await owner.BeginTransactionAsync())
        {
            await SetTenant(owner, transaction, tenant);
            await using var insert = new NpgsqlCommand("INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES ($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1)", owner, transaction);
            foreach (var value in new object[] {tenant, inbox, connection, new byte[32], new byte[32]}) insert.Parameters.AddWithValue(value);
            await insert.ExecuteNonQueryAsync();
            await using var invalid = new NpgsqlCommand("INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES ($1,$2,$3,0)", owner, transaction);
            foreach (var value in new object[] {tenant, inbox, Guid.NewGuid()}) invalid.Parameters.AddWithValue(value);
            await Assert.ThrowsAsync<PostgresException>(() => invalid.ExecuteNonQueryAsync());
        }
        Assert.Equal(0, await Count("integration.direct_event_inbox", tenant));
    }
    [Theory]
    [InlineData("direct_event_inbox", false)]
    [InlineData("direct_event_inbox", true)]
    [InlineData("direct_event_work", false)]
    [InlineData("direct_event_work", true)]
    [InlineData("direct_event_subscription_revision", false)]
    [InlineData("direct_event_subscription_revision", true)]
    [InlineData("direct_event_subscriptions", false)]
    [InlineData("direct_event_subscriptions", true)]
    public async Task Role_validation_rejects_missing_forced_rls_or_direct_privilege(string table, bool grant)
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        var role = new NpgsqlCommandBuilder().QuoteIdentifier(db.ApplicationRole);
        var sql = grant ? $"GRANT SELECT ON integration.{table} TO {role}" : $"ALTER TABLE integration.{table} NO FORCE ROW LEVEL SECURITY";
        await using var change = new NpgsqlCommand(sql, owner); await change.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema: true));
    }

    private static async Task SetTenant(NpgsqlConnection c, NpgsqlTransaction tx, Guid t)
    {
        await using var command = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", c, tx); command.Parameters.AddWithValue(t.ToString()); await command.ExecuteNonQueryAsync();
    }
}

public sealed class HistoricalDirectInboxStorageRollbackTests
{
    [Theory]
    [InlineData("20261201069000_DirectInboxStorage", "20261201068000_DirectInboxDedupAuthority", "DIRECT_INBOX_ROLLBACK_UNSAFE")]
    [InlineData("20261201076000_DirectEventRetention", "20261201075000_DirectEventDispatchLeases", "DIRECT_RETENTION_ROLLBACK_UNSAFE")]
    public async Task Rollback_preserves_accepted_inbox(string initial, string previous, string reason)
    {
        var db = new Integration.Fixtures.PostgresFixture(durableCommits: true);
        await db.InitializeAsync();
        try
        {
            await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
            await owner.OpenAsync();
            await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
                .UseNpgsql(owner, p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
            var migrator = context.GetService<IMigrator>();
            await migrator.MigrateAsync(initial);
            var tenant = Guid.NewGuid(); var connection = Guid.NewGuid(); var inbox = Guid.NewGuid();
            await using (var tx = await owner.BeginTransactionAsync())
            {
                await using (var seed = new NpgsqlCommand("INSERT INTO platform.tenants VALUES($1,'A','active',now())", owner, tx))
                { seed.Parameters.AddWithValue(tenant); await seed.ExecuteNonQueryAsync(); }
                await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", owner, tx))
                { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
                await using (var insert = new NpgsqlCommand("INSERT INTO integration.direct_connections(tenant_id,id,name,base_url) VALUES($1,$2,'fixture','https://example.test')", owner, tx))
                { insert.Parameters.AddWithValue(tenant); insert.Parameters.AddWithValue(connection); await insert.ExecuteNonQueryAsync(); }
                await using (var insert = new NpgsqlCommand("INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1)", owner, tx))
                { foreach (var value in new object[] {tenant, inbox, connection, new byte[32], new byte[32]}) insert.Parameters.AddWithValue(value); await insert.ExecuteNonQueryAsync(); }
                await tx.CommitAsync();
            }
            var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(previous));
            Assert.Equal("P0001", error.SqlState); Assert.Equal(reason, error.MessageText);
            Assert.Contains(initial, await context.Database.GetAppliedMigrationsAsync());
            await using var verifyTx = await owner.BeginTransactionAsync();
            await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", owner, verifyTx))
            { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
            await using var verify = new NpgsqlCommand("SELECT count(*) FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2", owner, verifyTx);
            verify.Parameters.AddWithValue(tenant); verify.Parameters.AddWithValue(inbox);
            Assert.Equal(1L, await verify.ExecuteScalarAsync());
        }
        finally { await db.DisposeAsync(); }
    }
}
