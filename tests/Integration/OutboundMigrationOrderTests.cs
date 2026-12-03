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
        await using var count = new NpgsqlCommand("SELECT count(*) FROM platform.\"__EFMigrationsHistory\"", connection);
        Assert.Equal(87L, await count.ExecuteScalarAsync());
        await migrator.MigrateAsync();
        Assert.Equal(89L, await count.ExecuteScalarAsync());
        await migrator.MigrateAsync(prior);
        Assert.Equal(87L, await count.ExecuteScalarAsync());
        await using var command = new NpgsqlCommand("SELECT to_regprocedure('platform.record_outbound_token_expiry(uuid,uuid,uuid,uuid,bigint)') IS NULL", connection);
        Assert.Equal(true, await command.ExecuteScalarAsync());
    }
}
