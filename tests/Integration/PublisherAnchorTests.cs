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
    public async Task ApplicationBoundaryRejectsGlobalPublisherPrivileges()
    {
        var fixture = new PostgresFixture();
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
            var appRole = PostgresFixture.Quote(fixture.ApplicationRole);
            await using var admin = new NpgsqlConnection(fixture.AdminConnectionString);
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin, "CREATE ROLE test_trust_admin NOLOGIN; CREATE ROLE test_inherited NOLOGIN");
            foreach (var (privilege, recipient) in new[]
            {
                ("EXECUTE ON FUNCTION platform.publish_install_discovery(uuid,uuid,bigint,uuid,bytea,jsonb,text,text,bytea,bigint,text,text,bytea,uuid)", "test_trust_admin"),
                ("EXECUTE ON FUNCTION platform.consume_initial_challenge(uuid,uuid,uuid,bytea,uuid)", "test_inherited"),
                ("EXECUTE ON FUNCTION platform.seal_initial_challenge(uuid,uuid,uuid,uuid,bytea,uuid[],bytea[])", "test_trust_admin"),
                ("SELECT ON integration.challenge_attempt_commitments", appRole),
                ("EXECUTE ON FUNCTION platform.finish_initial_challenge(uuid,uuid,uuid,text,integer,uuid)", appRole),
                ("EXECUTE ON FUNCTION platform.initial_challenge_evidence(uuid,uuid,uuid)", "test_inherited"),
                ("EXECUTE ON FUNCTION platform.restart_initial_challenge(uuid,uuid,uuid,uuid,bytea,uuid)", "test_trust_admin"),
                ("EXECUTE ON FUNCTION platform.reserve_initial_challenge(uuid,uuid)", "PUBLIC"),
                ("UPDATE ON integration.challenge_remediations", appRole),
                ("EXECUTE ON FUNCTION integration.lock_provisioning_installation(uuid,uuid)", appRole),
                ("EXECUTE ON FUNCTION integration.live_installation_authority(uuid,uuid)", "test_inherited"),
                ("EXECUTE ON FUNCTION platform.reconcile_publisher_revocation(uuid)", appRole),
                ("EXECUTE ON FUNCTION platform.claim_install_discovery(uuid)", appRole),
                ("EXECUTE ON FUNCTION platform.reject_install_discovery(uuid,uuid,bigint,uuid,text,uuid,boolean)", "test_inherited"),
                ("EXECUTE ON FUNCTION platform.enroll_publisher(text,text,bytea,text[],uuid)", appRole),
                ("EXECUTE ON FUNCTION platform.revoke_publisher(text,text,uuid)", "PUBLIC"),
                ("EXECUTE ON FUNCTION platform.revoke_publisher(text,text,uuid)", "test_trust_admin"),
                ("SELECT (revision) ON integration.publisher_anchors", "test_inherited"),
                ("UPDATE (revoked) ON integration.publisher_anchors", appRole),
                ("MAINTAIN ON integration.publisher_anchors", appRole),
                ("INSERT ON integration.publisher_anchor_audit", "PUBLIC"),
                ("DELETE ON integration.publisher_revocation_work", "test_trust_admin")
            })
            {
                var effectiveRecipient = recipient is "test_trust_admin" or "test_inherited" ? appRole : recipient;
                await PostgresFixture.ExecuteAsync(admin, $"GRANT {privilege} TO {effectiveRecipient}");
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    DatabaseRoleGrants.ValidateAsync(owner, fixture.ApplicationRole, default));
                await PostgresFixture.ExecuteAsync(admin, $"REVOKE {privilege} FROM {effectiveRecipient}");
                var afterRevoke = await Record.ExceptionAsync(() => DatabaseRoleGrants.ValidateAsync(owner, fixture.ApplicationRole, default));
                Assert.True(afterRevoke is null, $"Boundary remains invalid after revoking {privilege} from {effectiveRecipient}: {afterRevoke?.GetType().Name}");
            }
            foreach (var (role, options) in new[] { ("test_trust_admin", "INHERIT FALSE, SET TRUE"), ("test_inherited", "INHERIT TRUE, SET FALSE") })
            {
                await PostgresFixture.ExecuteAsync(admin, $"GRANT {role} TO {appRole} WITH {options}");
                await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, fixture.ApplicationRole, default));
                await PostgresFixture.ExecuteAsync(admin, $"REVOKE {role} FROM {appRole}");
                await DatabaseRoleGrants.ValidateAsync(owner, fixture.ApplicationRole, default);
            }
        }
        finally { await fixture.DisposeAsync(); }
    }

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
            await using var invalidLiteral = new NpgsqlCommand(enroll.Replace("demo.example.net", "[192.0.2.1]").Replace("key1", "unused"), admin);
            Assert.Equal("PUBLISHER_ANCHOR_INVALID", await invalidLiteral.ExecuteScalarAsync());
            await using (var probe = await admin.BeginTransactionAsync())
            {
                await using var validLiteral = new NpgsqlCommand(enroll.Replace("demo.example.net", "[2001:db8::1]").Replace("key1", "unused"), admin, probe);
                Assert.Equal("PUBLISHER_ENROLLED", await validLiteral.ExecuteScalarAsync());
                await probe.RollbackAsync();
            }
            await using var history = new NpgsqlCommand("SELECT count(*) FROM integration.publisher_anchor_audit WHERE revision IN (1,2) AND actor='anchor_operator'", owner);
            Assert.Equal(2L, await history.ExecuteScalarAsync());
        }
        finally { await fixture.DisposeAsync(); }
    }

    [Fact]
    public async Task PublisherHistoryPreventsRollbackAtItsMigrationBoundary()
    {
        await using var fixture = new PostgresFixture(durableCommits: true);
        await fixture.InitializeAsync();
        await using var owner = new NpgsqlConnection(fixture.MigrationConnectionString);
        await owner.OpenAsync();
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseNpgsql(owner, options => options.MigrationsHistoryTable(PlatformDbContext.HistoryTable,
                PlatformDbContext.HistorySchema)).Options);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201018000_PublisherAnchors");
        await PostgresFixture.ExecuteAsync(owner, "SELECT platform.enroll_publisher('demo.module','key1',decode(repeat('ab',32),'hex'),ARRAY['https://demo.example.net'],gen_random_uuid())");
        var rollback = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync("20261201017000_ReviewGuards"));
        Assert.Equal("PUBLISHER_TRUST_HISTORY_EXISTS", rollback.MessageText);
        await using var history = new NpgsqlCommand("SELECT count(*) FROM integration.publisher_anchor_audit", owner);
        Assert.Equal(1L, await history.ExecuteScalarAsync());
    }
}
