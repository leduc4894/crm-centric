using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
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
            await using var admin = new NpgsqlConnection(fixture.AdminConnectionString);
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin, """
                CREATE ROLE anchor_operator NOLOGIN;
                GRANT USAGE ON SCHEMA platform TO anchor_operator;
                GRANT EXECUTE ON FUNCTION platform.enroll_publisher(text,text,bytea,text[],uuid),
                    platform.revoke_publisher(text,text,uuid) TO anchor_operator;
                SET SESSION AUTHORIZATION anchor_operator;
                """);
            await using var create = new NpgsqlCommand(enroll, admin);
            Assert.Equal("PUBLISHER_ENROLLED", await create.ExecuteScalarAsync());
            async Task<string> RevokeAsync()
            {
                await using var session = new NpgsqlConnection(fixture.AdminConnectionString);
                await session.OpenAsync();
                await PostgresFixture.ExecuteAsync(session, "SET SESSION AUTHORIZATION anchor_operator");
                await using var retire = new NpgsqlCommand(revoke, session);
                return (string)(await retire.ExecuteScalarAsync())!;
            }
            var outcomes = await Task.WhenAll(RevokeAsync(), RevokeAsync());
            Assert.Contains("PUBLISHER_REVOKED", outcomes);
            Assert.Contains("PUBLISHER_ALREADY_REVOKED", outcomes);
            await using var work = new NpgsqlCommand("SELECT count(*) FROM integration.publisher_revocation_work WHERE revision=2", owner);
            Assert.Equal(1L, await work.ExecuteScalarAsync());
            Assert.Equal("PUBLISHER_KEY_ID_RESERVED", await create.ExecuteScalarAsync());
            await using var changeKey = new NpgsqlCommand(enroll.Replace("'ab'", "'cd'"), admin);
            Assert.Equal("PUBLISHER_KEY_ID_RESERVED", await changeKey.ExecuteScalarAsync());
            await using var noncanonical = new NpgsqlCommand(enroll.Replace("demo.example.net", "0x7f000001"), admin);
            Assert.Equal("PUBLISHER_ANCHOR_INVALID", await noncanonical.ExecuteScalarAsync());
            await using var history = new NpgsqlCommand("SELECT count(*) FROM integration.publisher_anchor_audit WHERE revision IN (1,2) AND actor='anchor_operator'", owner);
            Assert.Equal(2L, await history.ExecuteScalarAsync());
            var rollback = await Assert.ThrowsAsync<PostgresException>(() =>
                context.GetService<IMigrator>().MigrateAsync("20261201017000_ReviewGuards"));
            Assert.Equal("PUBLISHER_TRUST_HISTORY_EXISTS", rollback.MessageText);
            Assert.Equal(2L, await history.ExecuteScalarAsync());
        }
        finally { await fixture.DisposeAsync(); }
    }
}
