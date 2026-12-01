using System.Security.Cryptography;
using Integration.Fixtures;
using Npgsql;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class SecretProvisioningTests : SecretStoreIntegrationFixture
{
    private Task<object?> Status() => Sql("SELECT status FROM integration.credential_bindings WHERE operation_id=$1", operation);
    private Task<object?> Expire() => Sql("UPDATE integration.credential_bindings SET lease_until=clock_timestamp() WHERE operation_id=$1", operation);

    private async Task AddReceiptAsync()
    {
        await Sql("""
            INSERT INTO integration.install_requests(tenant_id,request_key,manifest_url,installation_id,actor_issuer,actor_subject)
                VALUES($1,$2,'https://example.test/manifest',$3,'issuer','subject')
            """, tenant, Guid.NewGuid(), installation);
        await Sql("INSERT INTO integration.discovery_work(tenant_id,installation_id) VALUES($1,$2)", tenant, installation);
    }

    [Fact]
    public async Task Terminal_discovery_failure_refuses_pending_key_confirmation()
    {
        await AddReceiptAsync();
        var provisioned = await Provision(Service());
        var reference = Assert.IsType<SecretReference>(provisioned.Reference);
        Assert.Equal(true, await Sql("SELECT platform.fail_install_discovery($1,$2,1,'MANIFEST_SIGNATURE_INVALID','fixture')",
            tenant, installation));
        await using var db = NpgsqlDataSource.Create(postgres.MigrationConnectionString);
        var verifier = new PendingProofKeyVerifier(db, Store, key);
        Assert.Equal("PROOF_KEY_INELIGIBLE", (await verifier.ConfirmAsync(tenant, installation, reference.Id, operation, value, default)).Reason);
        Assert.Equal(DBNull.Value, await Sql("SELECT proof_confirmation_id FROM integration.credential_bindings WHERE reference_id=$1", reference.Id));
        Assert.Equal("PROOF_KEY_FLOW_DEFERRED", (await Recover(Service())).Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unsupported_receipt_credentials_remain_pending_with_a_deferred_reason(bool successor)
    {
        var service = Service();
        var direction = successor ? SecretDirection.Inbound : SecretDirection.Outbound;
        SecretReference? prior = null;
        if (successor) prior = Assert.IsType<SecretReference>((await Provision(service)).Reference);
        else await AllowOutboundStorageAsync(tenant, installation);
        await AddReceiptAsync();
        var next = Guid.NewGuid();
        var result = prior is {} predecessor
            ? await new SecretLifecycle(database, Store, service).RotateAsync("issuer", "subject", tenant, installation,
                predecessor, direction, next, value, default)
            : await service.ProvisionAsync("issuer", "subject", tenant, installation, direction, next, value, default);
        Assert.Equal("PROOF_KEY_FLOW_DEFERRED", result.Reason);
        var recovered = await new SecretReconciler(service).ReconcileAsync("issuer", "subject", tenant, installation,
            direction, next, default);
        Assert.Equal("PROOF_KEY_FLOW_DEFERRED", recovered.Reason);
        Assert.Equal("pending", await Sql("SELECT status FROM integration.credential_bindings WHERE operation_id=$1", next));
    }

    [Fact]
    public async Task Receipt_provision_returns_the_pending_reference_after_successful_storage_write()
    {
        await AddReceiptAsync();
        var result = await Provision(Service());
        Assert.Equal("PROOF_KEY_CONFIRMATION_REQUIRED", result.Reason);
        Assert.NotNull(result.Reference);
        Assert.Equal("pending", await Status());
    }

    [Fact]
    public async Task Proof_key_confirmation_is_operator_only_and_survives_a_lost_storage_reply()
    {
        await AddReceiptAsync();
        var lost = await Provision(Service((t, i, d) => new Intercept(Store(t, i, d), async (r, op, v, ct) =>
        {
            Assert.Equal(SecretStatus.Success, (await Store(t, i, d).CreateOwnedAsync(r, op, v, ct)).Status);
            throw new HttpRequestException("Lost storage reply");
        })));
        Assert.Equal("reconcile", lost.State);
        var reference = Assert.IsType<SecretReference>(lost.Reference);
        Assert.Equal(false, await Sql("""
            SELECT has_function_privilege($1,'platform.confirm_pending_proof_key(uuid,uuid,uuid,uuid,bytea,uuid)','EXECUTE')
            """, postgres.ApplicationRole));
        await using var admin = new NpgsqlConnection(postgres.AdminConnectionString);
        await admin.OpenAsync();
        var password = Guid.NewGuid().ToString("N");
        await PostgresFixture.ExecuteAsync(admin, $"""
            CREATE ROLE proof_key_operator LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA platform TO proof_key_operator;
            GRANT EXECUTE ON FUNCTION platform.confirm_pending_proof_key(uuid,uuid,uuid,uuid,bytea,uuid) TO proof_key_operator;
            """);
        var login = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString)
            { Username = "proof_key_operator", Password = password, Pooling = false };
        await using var privileged = NpgsqlDataSource.Create(login.ConnectionString);
        var denied = await Assert.ThrowsAsync<PostgresException>(async () => { await using var c = await privileged.OpenConnectionAsync(); });
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        await PostgresFixture.ExecuteAsync(admin, $"GRANT CONNECT ON DATABASE {PostgresFixture.Quote(postgres.DatabaseName)} TO proof_key_operator");
        var verifier = new PendingProofKeyVerifier(privileged, Store, key);
        Assert.Equal("PROVISION_OWNERSHIP_CONFLICT", (await verifier.ConfirmAsync(tenant, installation, reference.Id,
            Guid.NewGuid(), value, default)).Reason);
        var confirmations = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            verifier.ConfirmAsync(tenant, installation, reference.Id, operation, value, default)));
        Assert.All(confirmations, confirmation => Assert.Equal("proof_ready", confirmation.State));
        Assert.Equal("proof_ready", await Status());
        Assert.Equal("proof_key_operator", await Sql("SELECT proof_confirmed_by FROM integration.credential_bindings WHERE operation_id=$1", operation));
        var lifecycle = new SecretLifecycle(database, Store, Service());
        Assert.Equal(SecretStatus.Denied, (await lifecycle.ReadAsync("issuer", "subject", tenant, installation, reference, default)).Status);
        Assert.Equal("revoked", (await lifecycle.RevokeAsync("issuer", "subject", tenant, installation, reference, default)).State);
        Assert.Equal("PROOF_KEY_INELIGIBLE", (await verifier.ConfirmAsync(tenant, installation, reference.Id, operation, value, default)).Reason);
    }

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

}
