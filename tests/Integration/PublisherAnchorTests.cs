using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public class PublisherAnchorTests
{
    [Fact]
    public async Task RevocationIsAuditedAndApplicationCannotManageTrust()
    {
        var fixture = new PostgresFixture(durableCommits: true);
        await fixture.InitializeAsync();
        try
        {
            await using var owner = new NpgsqlConnection(fixture.MigrationConnectionString);
            await owner.OpenAsync();
            await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
                .UseNpgsql(owner, options => options.MigrationsHistoryTable(PlatformDbContext.HistoryTable,
                    PlatformDbContext.HistorySchema)).Options);
            await context.Database.MigrateAsync();
            await DatabaseRoleGrants.ApplyAsync(owner, fixture.ApplicationRole, default);
            const string enroll = "SELECT platform.enroll_publisher('demo.module','key1',decode(repeat('ab',32),'hex'),ARRAY['https://demo.example.net'],gen_random_uuid())";
            const string revoke = "SELECT platform.revoke_publisher('demo.module','key1',gen_random_uuid())";
            await using var app = new NpgsqlConnection(fixture.ApplicationConnectionString);
            await app.OpenAsync();
            await using var denied = new NpgsqlCommand(enroll, app);
            var error = await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
            await using var create = new NpgsqlCommand(enroll, owner);
            Assert.Equal("PUBLISHER_ENROLLED", await create.ExecuteScalarAsync());
            await using var retire = new NpgsqlCommand(revoke, owner);
            Assert.Equal("PUBLISHER_REVOKED", await retire.ExecuteScalarAsync());
            Assert.Equal("PUBLISHER_ALREADY_REVOKED", await retire.ExecuteScalarAsync());
            Assert.Equal("PUBLISHER_KEY_ID_RESERVED", await create.ExecuteScalarAsync());
            await using var history = new NpgsqlCommand("SELECT count(*) FROM integration.publisher_anchor_audit WHERE revision IN (1,2) AND actor=session_user", owner);
            Assert.Equal(2L, await history.ExecuteScalarAsync());
        }
        finally { await fixture.DisposeAsync(); }
    }
}
