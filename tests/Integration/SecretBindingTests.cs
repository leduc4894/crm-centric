using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Infrastructure.Identity;
using Platform.Infrastructure.Secrets;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class SecretBindingTests : IAsyncLifetime
{
    private readonly PostgresFixture db = new();
    private readonly Guid tenant = Guid.NewGuid(), other = Guid.NewGuid(), installation = Guid.NewGuid();
    private NpgsqlConnection owner = null!, app = null!;
    private PlatformDbContext context = null!;

    public async Task InitializeAsync()
    {
        await db.InitializeAsync();
        owner = new(db.MigrationConnectionString);
        app = new(db.ApplicationConnectionString);
        await owner.OpenAsync();
        await app.OpenAsync();
        context = new(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        await context.Database.MigrateAsync();
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
        await Sql(owner,"INSERT INTO platform.staff_bindings VALUES('issuer','subject','active','fixture')");
        foreach (var id in new[] { tenant, other })
            await Sql(owner, "SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','test')", id);
    }

    private static async Task<object?> Sql(NpgsqlConnection connection, string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return await command.ExecuteScalarAsync();
    }

    private async Task<Guid> Bind(string direction = "inbound")
    {
        Assert.Equal(true, await Sql(owner, "SELECT to_regclass('integration.installations') IS NOT NULL"));
        await Sql(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        await Sql(owner, "INSERT INTO integration.installations(tenant_id,id) VALUES($1,$2) ON CONFLICT DO NOTHING", tenant, installation);
        await using var tx = await VerifiedTenantTransaction.BeginAsync(app,"issuer","subject",tenant,default);
        var result = await Sql(app, "SELECT platform.create_secret_binding($1,$2,$3,'key','issuer','subject',$4)",tenant,installation,direction,Guid.NewGuid());
        await tx.CommitAsync();
        return Assert.IsType<Guid>(result);
    }

    [Fact]
    public async Task TenantCannotReadOrMutateOtherTenantReference()
    {
        await Bind();
        Assert.Equal(new[] { "challenge_attempt_commitments", "challenge_remediations", "credential_bindings", "credential_work_holds", "discovery_work", "install_requests",
            "installation_challenges", "installation_uninstalls", "installations", "manifest_proofs", "manifest_snapshots" },
            (string[])(await Sql(owner,"SELECT array_agg(relname::text ORDER BY relname) FROM pg_class WHERE relnamespace='integration'::regnamespace AND relkind='r' AND relrowsecurity AND relforcerowsecurity AND relname IN ('challenge_attempt_commitments','challenge_remediations','credential_bindings','credential_work_holds','discovery_work','install_requests','installation_challenges','installation_uninstalls','installations','manifest_proofs','manifest_snapshots')"))!);
        await Sql(owner,"SELECT set_config('crm.tenant_id',$1,false)",other.ToString());
        Assert.Equal(0L,await Sql(owner,"SELECT count(*) FROM integration.credential_bindings"));
        await using var tx = await VerifiedTenantTransaction.BeginAsync(app,"issuer","subject",other,default);
        Assert.Equal(false, await Sql(owner,"SELECT has_table_privilege($1,'integration.credential_bindings','SELECT')", db.ApplicationRole));
        Assert.Equal(DBNull.Value, await Sql(app,"SELECT platform.create_secret_binding($1,$2,'outbound','other','issuer','subject',$3)",other,installation,Guid.NewGuid()));
        Assert.Equal(false, await Sql(owner,"SELECT has_table_privilege($1,'integration.credential_bindings','UPDATE,DELETE,INSERT')", db.ApplicationRole));
    }

    [Fact]
    public async Task PreAuthLookupReturnsOnlyBoundFields()
    {
        var reference = await Bind();
        await Bind("outbound");
        await using var command = new NpgsqlCommand("SELECT * FROM platform.inbound_binding($1,'key')", app);
        command.Parameters.Add(new NpgsqlParameter { Value = installation });
        await using var reader = await command.ExecuteReaderAsync();
        Assert.Equal(new[] {"tenant_id","reference_id","status"}, Enumerable.Range(0,reader.FieldCount).Select(reader.GetName));
        Assert.True(await reader.ReadAsync());
        Assert.Equal(tenant, reader.GetGuid(0));
        Assert.Equal(reference, reader.GetGuid(1));
        Assert.Equal("pending", reader.GetString(2));
        Assert.False(await reader.ReadAsync());
    }

    [Fact]
    public async Task DuplicateKeyAndDirectionAreRejected()
    {
        await Bind();
        Assert.Equal(PostgresErrorCodes.UniqueViolation,(await Assert.ThrowsAsync<PostgresException>(() => Bind())).SqlState);
        await Bind("outbound");
        Assert.Equal(2L, await Sql(owner,"SELECT count(*) FROM audit.entries WHERE action='secret.binding.created' AND tenant_id=$1",tenant));
    }

    [Fact]
    public async Task SpoofedReferenceDoesNotRevealExistence()
    {
        var existing = await Bind();
        await using var tx = await VerifiedTenantTransaction.BeginAsync(app,"issuer","subject",other,default);
        foreach (var id in new[] { existing, Guid.NewGuid() })
            Assert.Null(await Sql(app,"SELECT * FROM platform.read_secret_binding($1,$2,$3,'issuer','subject')",other,installation,id));
    }

    [Fact]
    public async Task StoreVerifiesActorAndScopesReferencesBeforeReturningThem()
    {
        await Bind();
        await using var database = NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var store = new SecretBindingStore(database);
        var created = await store.CreateAsync("issuer","subject",tenant,installation,SecretDirection.Outbound,"api",default);
        var binding = Assert.IsType<TenantSecretBinding>(created.Binding);
        Assert.Equal("pending", binding.Status);
        Assert.Equal(binding,(await store.ReadAsync("issuer","subject",tenant,installation,binding.Reference,default)).Binding);
        foreach (var reference in new[] {binding.Reference,SecretReference.Create()})
        {
            var hidden = await store.ReadAsync("issuer","subject",other,installation,reference,default);
            Assert.Null(hidden.Binding);
            Assert.Equal("BINDING_NOT_FOUND",hidden.Reason);
            Assert.NotEqual(Guid.Empty,hidden.CorrelationId);
        }
        Assert.Null((await store.ReadAsync("issuer","unknown",tenant,installation,binding.Reference,default)).Binding);
        Assert.Equal("BINDING_CONFLICT",(await store.CreateAsync("issuer","subject",tenant,installation,SecretDirection.Outbound,"api",default)).Reason);
        Assert.Equal("WEBHOOK_AUTH_INVALID",(await store.LookupInboundAsync(installation,"api",default)).Reason);
        Assert.Equal(tenant,(await store.LookupInboundAsync(installation,"key",default)).Binding!.TenantId);
        await WithLegacyBindings(async (legacyOwner, migrator) =>
        {
            await Sql(legacyOwner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
            await Sql(legacyOwner, "INSERT INTO integration.installations(tenant_id,id) VALUES($1,$2)", tenant, installation);
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync("20261127041000_AtomicContactNote"));
            Assert.Contains("forward fix", blocked.MessageText);
        });
    }

    [Fact]
    public async Task MalformedBindingArgumentsHaveCorrelatedErrorsBeforeDatabaseAccess()
    {
        await using var database = NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var store = new SecretBindingStore(database);
        AssertClosed(await store.LookupInboundAsync(installation,null!,default), "WEBHOOK_AUTH_INVALID");

        // Every invalid argument must still be classified when the database is unavailable.
        await database.DisposeAsync();
        foreach (var key in new[] { null!, "", " ", "key/", "é", "key\n", new string('a',65) })
        {
            AssertClosed(await store.LookupInboundAsync(installation,key,default), "WEBHOOK_AUTH_INVALID");
            AssertClosed(await store.CreateAsync("issuer","subject",tenant,installation,SecretDirection.Inbound,key,default), "BINDING_INVALID");
        }
        foreach (var (issuer, subject) in new[] { (null!, "subject"), ("issuer", null!), (" ", "subject"), ("issuer", ""),
            ("issuer", "\0"), ("issuer", "\uD800"), (new string('a',2049), "subject"), ("issuer",new string('a',257)) })
        {
            AssertClosed(await store.CreateAsync(issuer,subject,tenant,installation,SecretDirection.Inbound,"key",default), "BINDING_INVALID");
            AssertClosed(await store.ReadAsync(issuer,subject,tenant,installation,SecretReference.Create(),default), "BINDING_INVALID");
        }
        AssertClosed(await store.CreateAsync("issuer","subject",tenant,installation,(SecretDirection)42,"key",default), "BINDING_INVALID");
    }

    private static void AssertClosed<T>(BindingResult<T> result, string reason) where T : class
    {
        Assert.Null(result.Binding);
        Assert.Equal(reason, result.Reason);
        Assert.NotEqual(Guid.Empty, result.CorrelationId);
    }

    [Fact]
    public async Task AuditFailureRollsBackBinding()
    {
        await Bind();
        await using (var tx = await VerifiedTenantTransaction.BeginAsync(app,"issuer","subject",tenant,default))
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(() => Sql(app,
                "SELECT platform.create_secret_binding($1,$2,'inbound','second','issuer','subject',NULL)",tenant,installation));
            Assert.Equal(PostgresErrorCodes.NotNullViolation,failure.SqlState);
        }
        Assert.Equal(1L,await Sql(owner,"SELECT count(*) FROM integration.credential_bindings"));
    }

    [Fact]
    public async Task DowngradePreservesExistingTenant()
    {
        await WithLegacyBindings(async (legacyOwner, migrator) =>
        {
            await migrator.MigrateAsync("20261127041000_AtomicContactNote");
            Assert.Equal(tenant, await Sql(legacyOwner,"SELECT id FROM platform.tenants WHERE id=$1",tenant));
            Assert.Equal(DBNull.Value, await Sql(legacyOwner,"SELECT to_regclass('integration.credential_bindings')::text"));
        });
    }

    private async Task WithLegacyBindings(Func<NpgsqlConnection, IMigrator, Task> verify)
    {
        var legacy = new PostgresFixture();
        await legacy.InitializeAsync();
        try
        {
            await using var legacyOwner = new NpgsqlConnection(legacy.MigrationConnectionString);
            await legacyOwner.OpenAsync();
            await using var legacyContext = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(legacyOwner,
                p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
            var migrator = legacyContext.GetService<IMigrator>();
            await migrator.MigrateAsync("20261201010000_IntegrationBindings");
            await Sql(legacyOwner, "SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','test')", tenant);
            await verify(legacyOwner, migrator);
        }
        finally { await legacy.DisposeAsync(); }
    }

    public async Task DisposeAsync()
    {
        await context.DisposeAsync();
        await app.DisposeAsync();
        await owner.DisposeAsync();
        await db.DisposeAsync();
    }
}
