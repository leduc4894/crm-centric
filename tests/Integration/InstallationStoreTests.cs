using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Infrastructure.Integration;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class InstallationStoreTests : IAsyncLifetime
{
    private readonly PostgresFixture db = new(durableCommits: true);
    private readonly Guid tenant = Guid.NewGuid(), other = Guid.NewGuid();
    private NpgsqlConnection owner = null!;
    private NpgsqlConnection app = null!;
    private PlatformDbContext context = null!;

    public async Task InitializeAsync()
    {
        await db.InitializeAsync();
        owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        await context.Database.MigrateAsync();
        foreach (var id in new[] { tenant, other })
            await Execute(owner, "SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','correlation')", id);
        await Execute(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','test')");
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
        app = new NpgsqlConnection(db.ApplicationConnectionString);
        await app.OpenAsync();
    }

    public async Task DisposeAsync()
    {
        if (app is not null) await app.DisposeAsync();
        if (context is not null) await context.DisposeAsync();
        if (owner is not null) await owner.DisposeAsync();
        await db.DisposeAsync();
    }

    private static async Task<object?> Execute(NpgsqlConnection connection, string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return await command.ExecuteScalarAsync();
    }

    [Fact]
    public async Task Commit_creates_one_durable_work_and_replay_preserves_receipt()
    {
        var key = Guid.NewGuid();
        var first = await InstallationStore.CreateAsync(app, tenant, "issuer", "subject", key, "https://module.example/manifest.json", Guid.NewGuid(), default);
        var retry = await InstallationStore.CreateAsync(app, tenant, "issuer", "subject", key, "https://module.example/manifest.json", Guid.NewGuid(), default);
        Assert.Equal(first, retry);
        await Execute(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        Assert.Equal(1L, await Execute(owner, "SELECT count(*) FROM platform.installations"));
        Assert.Equal(1L, await Execute(owner, "SELECT count(*) FROM platform.installation_work"));
        Assert.Equal(1L, await Execute(owner, "SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.accepted'", tenant));
        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() => InstallationStore.CreateAsync(app, tenant, "issuer", "subject", key, "https://module.example/other.json", Guid.NewGuid(), default));
        Assert.Equal("INSTALL_IDEMPOTENCY_CONFLICT", conflict.Message);
    }

    [Fact]
    public async Task Lost_commit_acknowledgement_returns_unknown_and_retry_recovers_the_original_receipt()
    {
        var idempotency=Guid.NewGuid(); var correlation=Guid.NewGuid();
        var original=new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString) { SslMode=SslMode.Disable,Pooling=false };
        await using var proxy=await PostgresCommitDropProxy.StartAsync(original.Host,original.Port);
        var proxied=new NpgsqlConnectionStringBuilder(original.ConnectionString) { Host="127.0.0.1",Port=proxy.Port };
        await using (var connection=new NpgsqlConnection(proxied.ConnectionString))
        {
            await connection.OpenAsync();
            proxy.DropNextCommitAcknowledgement();
            var error=await Assert.ThrowsAsync<InvalidOperationException>(() => InstallationStore.CreateAsync(connection,tenant,"issuer","subject",idempotency,"https://module.example/manifest.json",correlation,default));
            Assert.Equal("INSTALL_COMMIT_UNKNOWN",error.Message);
            Assert.True(proxy.DroppedCommit);
        }
        var retry=await InstallationStore.CreateAsync(app,tenant,"issuer","subject",idempotency,"https://module.example/manifest.json",Guid.NewGuid(),default);
        Assert.Equal(correlation,retry.CorrelationId);
        await Execute(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        Assert.Equal(1L,await Execute(owner,"SELECT count(*) FROM platform.installations"));
        Assert.Equal(1L,await Execute(owner,"SELECT count(*) FROM platform.installation_work"));
        Assert.Equal(1L,await Execute(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.accepted'",tenant));
    }

    [Fact]
    public async Task Different_tenant_and_unverified_identity_cannot_reuse_receipt()
    {
        var key = Guid.NewGuid();
        var first = await InstallationStore.CreateAsync(app, tenant, "issuer", "subject", key, "https://module.example/manifest.json", Guid.NewGuid(), default);
        var second = await InstallationStore.CreateAsync(app, other, "issuer", "subject", key, "https://module.example/manifest.json", Guid.NewGuid(), default);
        Assert.NotEqual(first.InstallationId, second.InstallationId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => InstallationStore.CreateAsync(app, tenant, "issuer", "other", key, "https://module.example/manifest.json", Guid.NewGuid(), default));
    }

    [Theory]
    [InlineData("repeatable read")]
    [InlineData("serializable")]
    public async Task Acceptance_uses_read_committed_even_when_session_default_is_stricter(string isolation)
    {
        await Execute(owner, "CREATE FUNCTION platform.test_check_acceptance_isolation() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'wrong isolation'; END IF; RETURN NEW; END $$");
        await Execute(owner, "CREATE TRIGGER test_check_acceptance_isolation BEFORE INSERT ON platform.installation_work FOR EACH ROW EXECUTE FUNCTION platform.test_check_acceptance_isolation()");
        await Execute(app, $"SET default_transaction_isolation = '{isolation}'");
        await InstallationStore.CreateAsync(app, tenant, "issuer", "subject", Guid.NewGuid(), "https://module.example/manifest.json", Guid.NewGuid(), default);
    }

    [Fact]
    public async Task Concurrent_retries_share_one_receipt_and_work()
    {
        var key = Guid.NewGuid();
        async Task<InstallationReceipt> Submit()
        {
            await using var connection = new NpgsqlConnection(db.ApplicationConnectionString);
            await connection.OpenAsync();
            await Execute(connection, "SET default_transaction_isolation = 'repeatable read'");
            return await InstallationStore.CreateAsync(connection, tenant, "issuer", "subject", key,
                "https://module.example/manifest.json", Guid.NewGuid(), default);
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Submit()));
        Assert.All(results, receipt => Assert.Equal(results[0], receipt));
        await Execute(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        Assert.Equal(1L, await Execute(owner, "SELECT count(*) FROM platform.installations"));
        Assert.Equal(1L, await Execute(owner, "SELECT count(*) FROM platform.installation_work"));
    }

    [Fact]
    public async Task Concurrent_same_key_different_urls_has_one_winner()
    {
        var key = Guid.NewGuid();
        async Task<(string Url, InstallationReceipt? Receipt, Exception? Error)> Submit(string url)
        {
            await using var connection = new NpgsqlConnection(db.ApplicationConnectionString);
            await connection.OpenAsync();
            await Execute(connection, "SET default_transaction_isolation = 'serializable'");
            try { return (url, await InstallationStore.CreateAsync(connection, tenant, "issuer", "subject", key, url, Guid.NewGuid(), default), null); }
            catch (Exception ex) { return (url, null, ex); }
        }
        var results = await Task.WhenAll(Submit("https://module.example/a.json"), Submit("https://module.example/a.json"),
            Submit("https://module.example/b.json"), Submit("https://module.example/b.json"));
        var accepted = results.Where(r => r.Receipt is not null).ToArray();
        var rejected = results.Where(r => r.Error is not null).ToArray();
        Assert.Equal(2, accepted.Length);
        Assert.Equal(2, rejected.Length);
        Assert.All(accepted, r => Assert.Equal(accepted[0].Receipt, r.Receipt));
        Assert.All(rejected, r => Assert.Equal("INSTALL_IDEMPOTENCY_CONFLICT", Assert.IsType<InvalidOperationException>(r.Error).Message));
        Assert.All(rejected, r => Assert.NotEqual(accepted[0].Url, r.Url));
        await Execute(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        Assert.Equal(1L, await Execute(owner, "SELECT count(*) FROM platform.installations"));
        Assert.Equal(1L, await Execute(owner, "SELECT count(*) FROM platform.installation_work"));
    }

    [Fact]
    public async Task Non_admin_and_revoked_staff_are_denied_without_writes()
    {
        await Execute(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        await Execute(owner, "INSERT INTO platform.memberships(tenant_id,id,issuer,subject,role,status,version) VALUES($1,$2,'issuer','agent','agent','active',1)", tenant, Guid.NewGuid());
        await Execute(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','agent','active','test')");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => InstallationStore.CreateAsync(app, tenant, "issuer", "agent", Guid.NewGuid(), "https://module.example/manifest.json", Guid.NewGuid(), default));
        await Execute(owner, "UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => InstallationStore.CreateAsync(app, tenant, "issuer", "subject", Guid.NewGuid(), "https://module.example/manifest.json", Guid.NewGuid(), default));
        await Execute(owner, "UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        await Execute(owner, "UPDATE platform.staff_bindings SET status='revoked' WHERE issuer='issuer' AND subject='subject'");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => InstallationStore.CreateAsync(app, tenant, "issuer", "subject", Guid.NewGuid(), "https://module.example/manifest.json", Guid.NewGuid(), default));
        Assert.Equal(0L, await Execute(owner, "SELECT count(*) FROM platform.installations"));
        Assert.Equal(0L, await Execute(owner, "SELECT count(*) FROM platform.installation_work"));
    }

    [Fact]
    public async Task Audit_failure_rolls_back_installation_and_work()
    {
        await Execute(owner, "CREATE FUNCTION audit.test_fail_installation() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.action = 'installation.accepted' THEN RAISE EXCEPTION 'injected'; END IF; RETURN NEW; END $$");
        await Execute(owner, "CREATE TRIGGER test_fail_installation BEFORE INSERT ON audit.entries FOR EACH ROW EXECUTE FUNCTION audit.test_fail_installation()");
        await Assert.ThrowsAsync<PostgresException>(() => InstallationStore.CreateAsync(app, tenant, "issuer", "subject", Guid.NewGuid(), "https://module.example/manifest.json", Guid.NewGuid(), default));
        await Execute(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        Assert.Equal(0L, await Execute(owner, "SELECT count(*) FROM platform.installations"));
        Assert.Equal(0L, await Execute(owner, "SELECT count(*) FROM platform.installation_work"));
    }

    [Fact]
    public async Task Work_insert_failure_rolls_back_installation_and_idempotency()
    {
        await Execute(owner, "CREATE FUNCTION platform.test_fail_work() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected'; END $$");
        await Execute(owner, "CREATE TRIGGER test_fail_work BEFORE INSERT ON platform.installation_work FOR EACH ROW EXECUTE FUNCTION platform.test_fail_work()");
        await Assert.ThrowsAsync<PostgresException>(() => InstallationStore.CreateAsync(app, tenant, "issuer", "subject", Guid.NewGuid(), "https://module.example/manifest.json", Guid.NewGuid(), default));
        await Execute(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        Assert.Equal(0L, await Execute(owner, "SELECT count(*) FROM platform.installations"));
        Assert.Equal(0L, await Execute(owner, "SELECT count(*) FROM platform.installation_work"));
    }
}
