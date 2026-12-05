using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class OutboundMigrationOrderTests : IAsyncLifetime
{
    private readonly PostgresFixture database = new();
    public Task InitializeAsync() => database.InitializeAsync();
    public Task DisposeAsync() => database.DisposeAsync();

    [Fact]
    public async Task Outbound_upgrade_and_rollback_keep_existing_migration_boundary()
    {
        await using var connection = new NpgsqlConnection(database.MigrationConnectionString);
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(connection,
            x => x.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options;
        await using var context = new PlatformDbContext(options);
        var migrator = context.GetService<IMigrator>();
        const string prior = "20261201082000_DirectConnectionRetirement";
        await migrator.MigrateAsync(prior);
        const string outbound = "20261201084000_OutboundObservedExpiry";
        var all = context.Database.GetMigrations().ToArray();
        var priorIndex = Array.IndexOf(all, prior);
        var outboundIndex = Array.IndexOf(all, outbound);
        Assert.True(priorIndex >= 0 && outboundIndex == priorIndex + 2);
        Assert.Equal("20261201083000_OutboundLifecycleRetirement", all[priorIndex + 1]);
        Assert.Equal(all.Take(priorIndex + 1), await context.Database.GetAppliedMigrationsAsync());
        await migrator.MigrateAsync(outbound);
        Assert.Equal(all.Take(outboundIndex + 1), await context.Database.GetAppliedMigrationsAsync());
        await using var command = new NpgsqlCommand("SELECT to_regprocedure('platform.record_outbound_token_expiry(uuid,uuid,uuid,uuid,bigint)') IS NOT NULL", connection);
        Assert.Equal(true, await command.ExecuteScalarAsync());
        await migrator.MigrateAsync(prior);
        Assert.Equal(all.Take(priorIndex + 1), await context.Database.GetAppliedMigrationsAsync());
        Assert.Equal(false, await command.ExecuteScalarAsync());
    }
}
