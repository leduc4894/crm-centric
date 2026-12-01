using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class SecretProvisioningTests : IAsyncLifetime
{
    private readonly PostgresFixture postgres = new(durableCommits: true);
    private readonly OpenBaoFixture bao = new();
    private readonly Guid tenant = Guid.NewGuid(), installation = Guid.NewGuid(), operation = Guid.NewGuid();
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32), value = RandomNumberGenerator.GetBytes(32);
    private NpgsqlDataSource database = null!;
    private NpgsqlConnection owner = null!;
    private OpenBaoIdentity identity = null!;
    private HttpClient admin = null!;

    public async Task InitializeAsync()
    {
        await postgres.InitializeAsync();
        database = NpgsqlDataSource.Create(postgres.ApplicationConnectionString);
        owner = new(postgres.MigrationConnectionString);
        await owner.OpenAsync();
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseNpgsql(owner, p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        await context.Database.MigrateAsync();
        await DatabaseRoleGrants.ApplyAsync(owner, postgres.ApplicationRole, default);
        await Sql("INSERT INTO platform.staff_bindings VALUES('issuer','subject','active','fixture')");
        await Sql("SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','test')", tenant);
        await Sql("SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        await Sql("INSERT INTO integration.installations(tenant_id,id) VALUES($1,$2)", tenant, installation);
        await bao.StartAsync();
        await bao.InitializeAsync();
        await bao.UnsealAsync();
        admin = bao.CreateOperatorClient();
        await Configure("sys/mounts/secret", new { type = "kv", options = new { version = "2" } });
        await Configure("sys/auth/approle", new { type = "approle" });
        await Configure("sys/policies/acl/inbound", new { policy = "path \"secret/data/inbound/*\" { capabilities = [\"read\",\"create\",\"update\"] }" });
        await Configure("auth/approle/role/inbound", new { token_policies = "inbound", token_ttl = 900, token_max_ttl = 3600, secret_id_num_uses = 1, secret_id_ttl = 300 });
        var role = await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/inbound/role-id");
        using var wrap = new HttpRequestMessage(HttpMethod.Post, "v1/auth/approle/role/inbound/secret-id");
        wrap.Headers.Add("X-Vault-Wrap-TTL", "5m");
        using var response = await admin.SendAsync(wrap);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        identity = new(bao.Address, bao.Authority, "inbound", role.GetProperty("data").GetProperty("role_id").GetString()!,
            json.GetProperty("wrap_info").GetProperty("token").GetString()!);
    }

    private async Task Configure(string path, object body)
    {
        using var response = await admin.PostAsJsonAsync("v1/" + path, body);
        response.EnsureSuccessStatusCode();
    }

    private async Task<object?> Sql(string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, owner);
        foreach (var v in values) command.Parameters.Add(new NpgsqlParameter { Value = v });
        return await command.ExecuteScalarAsync();
    }

    private OpenBaoSecretStore Store(Guid t, Guid i, SecretDirection d) =>
        new(identity, t, i, d, NullLogger<OpenBaoSecretStore>.Instance);

    private SecretProvisioner Service(Func<Guid, Guid, SecretDirection, IOperationSecretStore>? resolve = null) =>
        new(database, resolve ?? Store, key);

    private Task<ProvisionResult> Provision(SecretProvisioner service, byte[]? payload = null) =>
        service.ProvisionAsync("issuer", "subject", tenant, installation, SecretDirection.Inbound, operation, payload ?? value, default);

    private Task<ProvisionResult> Recover(SecretProvisioner service) =>
        new SecretReconciler(service).ReconcileAsync("issuer", "subject", tenant, installation, SecretDirection.Inbound, operation, default);

    private Task<object?> Status() => Sql("SELECT status FROM integration.credential_bindings WHERE operation_id=$1", operation);
    private Task<object?> Expire() => Sql("UPDATE integration.credential_bindings SET lease_until=clock_timestamp() WHERE operation_id=$1", operation);

    [Fact]
    public async Task CrashBeforeWriteLeavesPending()
    {
        await Assert.ThrowsAsync<OperationCanceledException>(() => Provision(Service((_, _, _) => throw new OperationCanceledException())));
        Assert.Equal("pending", await Status());
        Assert.Equal("conflict", (await Provision(Service(), RandomNumberGenerator.GetBytes(32))).State);
        await Expire();
        Assert.Equal("pending", (await Recover(Service())).State);
        Assert.Equal("active", (await Provision(Service())).State);
    }

    private sealed class Intercept(OpenBaoSecretStore inner,
        Func<SecretReference, Guid, ReadOnlyMemory<byte>, CancellationToken, Task<SecretResult>> write) : IOperationSecretStore
    {
        public Task<SecretResult> CreateOwnedAsync(SecretReference r, Guid op, ReadOnlyMemory<byte> v, CancellationToken ct) =>
            write(r, op, v, ct);
        public Task<SecretResult> ReadAsync(SecretReference r, CancellationToken ct) => inner.ReadAsync(r, ct);
    }

    [Fact]
    public async Task WriteSucceededResponseLostReconcilesSameOperation()
    {
        var result = await Provision(Service((t, i, d) => new Intercept(Store(t, i, d), async (r, op, v, ct) =>
        {
            Assert.Equal(SecretStatus.Success, (await Store(t, i, d).CreateOwnedAsync(r, op, v, ct)).Status);
            throw new HttpRequestException(HttpRequestError.ResponseEnded, "Simulated lost response");
        })));
        Assert.Equal("reconcile", result.State);
        Assert.Equal("PROVISION_WRITE_UNKNOWN", result.Reason);
        Assert.Equal("active", (await Recover(Service())).State);
        Assert.Equal(result.Reference, (await Provision(Service())).Reference);
    }

    [Fact]
    public async Task ConcurrentRetriesDoNotOverwrite()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Provision(Service((t, i, d) => new Intercept(Store(t, i, d), async (r, op, v, ct) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
            return await Store(t, i, d).CreateOwnedAsync(r, op, v, ct);
        })));
        SecretReference reference;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("pending", (await Provision(Service())).State);
            await Expire();
            var winner = await Provision(Service());
            Assert.Equal("active", winner.State);
            reference = Assert.IsType<SecretReference>(winner.Reference);
        }
        finally { release.TrySetResult(); }
        Assert.Equal("PROVISION_LEASE_LOST", (await first).Reason);
        var stored = await Store(tenant, installation, SecretDirection.Inbound).ReadAsync(reference, default);
        Assert.Equal(SecretStatus.Success, stored.Status);
        Assert.Equal(1, stored.Version);
        Assert.Equal(operation, stored.OperationId);
        Assert.True(CryptographicOperations.FixedTimeEquals(value, stored.Value.Span));
        Assert.Equal("active", await Status());
        Assert.Equal(1L, await Sql("SELECT count(*) FROM integration.credential_bindings"));
        Assert.Equal(1L, await Sql("SELECT count(*) FROM audit.entries WHERE action='secret.binding.activated'"));
        Assert.Equal("conflict", (await Provision(Service(), RandomNumberGenerator.GetBytes(32))).State);
    }

    [Fact]
    public async Task CreationAuditRollbackRequiresOriginalProvisionRequest()
    {
        await Sql("ALTER TABLE audit.entries ADD CONSTRAINT fixture_failure CHECK(action <> 'secret.binding.created')");
        var result = await Provision(Service((_, _, _) => throw new InvalidOperationException("Missing intent")));
        Assert.Equal("failed", result.State);
        Assert.Equal("PROVISION_UNAVAILABLE", result.Reason);
        Assert.NotEqual(Guid.Empty, result.CorrelationId);
        Assert.Null(await Status());
        Assert.Equal("PROVISION_NOT_FOUND", (await Recover(Service())).Reason);
        await Sql("ALTER TABLE audit.entries DROP CONSTRAINT fixture_failure");
        Assert.Equal("active", (await Provision(Service())).State);
    }

    [Fact]
    public async Task LostIntentCommitAcknowledgmentReturnsUnknownAndSamePayloadCanRetry()
    {
        await Sql("""
            CREATE FUNCTION integration.hold_intent_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM pg_advisory_xact_lock(49851); RETURN NULL; END $$;
            CREATE CONSTRAINT TRIGGER hold_intent_commit AFTER INSERT ON integration.credential_bindings
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION integration.hold_intent_commit()
            """);
        await using var observer = new NpgsqlConnection(postgres.AdminConnectionString);
        await observer.OpenAsync();
        await PostgresFixture.ExecuteAsync(observer, "SELECT pg_advisory_lock(49851)");
        var settings = new NpgsqlConnectionStringBuilder(postgres.ApplicationConnectionString);
        await using var gate = new PostgresReplyGate(settings.Port);
        settings.Host = "127.0.0.1";
        settings.Port = gate.Port;
        settings.Pooling = false;
        await using var proxied = NpgsqlDataSource.Create(settings.ConnectionString);
        var response = Provision(new(proxied, Store, key));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var blocked = new NpgsqlCommand("""
            SELECT EXISTS(SELECT FROM pg_stat_activity WHERE usename=$1 AND pg_backend_pid()=ANY(pg_blocking_pids(pid))
                AND lower(trim(query)) LIKE 'commit%')
            """, observer);
        blocked.Parameters.Add(new NpgsqlParameter { Value = postgres.ApplicationRole });
        while (await blocked.ExecuteScalarAsync(timeout.Token) is not true)
            await Task.Delay(25, timeout.Token);
        gate.HoldReplies();
        await PostgresFixture.ExecuteAsync(observer, "SELECT pg_advisory_unlock(49851)");
        await gate.ReplyWithheld.WaitAsync(timeout.Token);
        gate.Disconnect();

        var result = await response.WaitAsync(timeout.Token);
        Assert.Equal("unknown", result.State);
        Assert.Equal("PROVISION_COMMIT_UNKNOWN", result.Reason);
        Assert.NotEqual(Guid.Empty, result.CorrelationId);
        Assert.Equal("pending", await Status());
        await Expire();
        Assert.Equal("active", (await Provision(Service())).State);
    }

    [Fact]
    public async Task CrashAfterWriteBeforeDbCommitRecovers()
    {
        await Sql("ALTER TABLE audit.entries ADD CONSTRAINT fixture_failure CHECK(action <> 'secret.binding.activated')");
        var result = await Provision(Service());
        Assert.Equal("pending", result.State);
        Assert.Equal("PROVISION_UNAVAILABLE", result.Reason);
        Assert.Equal("pending", await Status());
        await Sql("ALTER TABLE audit.entries DROP CONSTRAINT fixture_failure");
        await Expire();
        Assert.Equal("active", (await Recover(Service())).State);
    }

    [Fact]
    public async Task UnownedSecretNeverActivated()
    {
        var result = await Provision(Service((t, i, d) => new Intercept(Store(t, i, d), (r, _, v, ct) =>
            Store(t, i, d).CreateOwnedAsync(r, Guid.NewGuid(), v, ct))));
        Assert.Equal("reconcile", result.State);
        Assert.Equal("PROVISION_OWNERSHIP_CONFLICT", (await Recover(Service())).Reason);
        Assert.Equal("reconcile", await Status());
    }

    [Fact]
    public async Task ProvisioningRequiresActiveStaffManagerBeforeStorageAccess()
    {
        await Sql("INSERT INTO platform.staff_bindings VALUES('issuer','agent','active','fixture'),('issuer','former','revoked','fixture')");
        await Sql("INSERT INTO platform.memberships VALUES($1,gen_random_uuid(),'issuer','agent','agent','active',1),($1,gen_random_uuid(),'issuer','former','admin','active',1)", tenant);
        var otherTenant = Guid.NewGuid();
        await Sql("SELECT platform.create_tenant_with_owner($1,'Other','issuer','subject','test')", otherTenant);
        var blocked = Service((_, _, _) => throw new InvalidOperationException("Unauthorized resolver use"));
        foreach (var (actor, t) in new[] { ("agent", tenant), ("former", tenant), ("subject", otherTenant) })
        {
            var result = await blocked.ProvisionAsync("issuer", actor, t, installation, SecretDirection.Inbound, operation, value, default);
            Assert.Equal("PROVISION_NOT_FOUND", result.Reason);
            Assert.NotEqual(Guid.Empty, result.CorrelationId);
        }
    }

    [Fact]
    public async Task MatchingOperationWithDifferentStoredPayloadCannotActivate()
    {
        var result = await Provision(Service((t, i, d) => new Intercept(Store(t, i, d), (r, op, _, ct) =>
            Store(t, i, d).CreateOwnedAsync(r, op, RandomNumberGenerator.GetBytes(32), ct))));
        Assert.Equal("PROVISION_OWNERSHIP_CONFLICT", result.Reason);
        Assert.Equal("reconcile", await Status());
    }

    public async Task DisposeAsync()
    {
        identity?.Dispose();
        admin?.Dispose();
        await bao.DisposeAsync();
        await owner.DisposeAsync();
        await database.DisposeAsync();
        await postgres.DisposeAsync();
    }
}
