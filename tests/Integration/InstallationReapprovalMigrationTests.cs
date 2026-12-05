using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class InstallationReapprovalMigrationTests
{
    [Fact]
    public async Task Rollback_rejects_retained_reapproval_audit_evidence()
    {
        var db = new PostgresFixture(durableCommits: true);
        await db.InitializeAsync();
        try
        {
            await using var connection = new NpgsqlConnection(db.MigrationConnectionString);
            await connection.OpenAsync();
            await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
                .UseNpgsql(connection, p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
            var migrator = context.GetService<IMigrator>();
            await migrator.MigrateAsync("20261201041000_InstallationReapproval");
            var tenant = Guid.NewGuid();
            var target = Guid.NewGuid();
            await using (var tx = await connection.BeginTransactionAsync())
            {
                await using (var seed = new NpgsqlCommand("INSERT INTO platform.tenants VALUES ($1,'A','active',now())", connection, tx))
                { seed.Parameters.AddWithValue(tenant); await seed.ExecuteNonQueryAsync(); }
                await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", connection, tx))
                { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
                await using (var audit = new NpgsqlCommand("INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id) VALUES(gen_random_uuid(),$1,'fixture','owner','installation.reapproval_requested',$2,'{}','fixture')", connection, tx))
                { audit.Parameters.AddWithValue(tenant); audit.Parameters.AddWithValue(target); await audit.ExecuteNonQueryAsync(); }
                await tx.CommitAsync();
            }
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync("20261201040000_OperatorProvisionAuthority"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, blocked.SqlState);
            Assert.Equal("entries_action_check", blocked.ConstraintName);
            Assert.Contains("20261201041000_InstallationReapproval", await context.Database.GetAppliedMigrationsAsync());
            await using var verify = new NpgsqlCommand("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.reapproval_requested'", connection);
            verify.Parameters.AddWithValue(tenant);
            verify.Parameters.AddWithValue(target);
            Assert.Equal(1L, await verify.ExecuteScalarAsync());
        }
        finally { await db.DisposeAsync(); }
    }
}
