using System.Security.Cryptography;
using Integration.Fixtures;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class SecretLifecycleTests : SecretStoreIntegrationFixture
{
    private SecretLifecycle Lifecycle() => new(database, Store, Service());
    private async Task<SecretReference> Active() => (await Provision(Service())).Reference!.Value;
    private Task<SecretResult> Read(SecretReference r) =>
        Lifecycle().ReadAsync("issuer", "subject", tenant, installation, r, default);

    [Fact]
    public async Task RotationAcceptsOnlyBoundedV1Overlap()
    {
        var old = await Active();
        var nextOperation = Guid.NewGuid();
        var nextValue = RandomNumberGenerator.GetBytes(32);
        var rotated = await Lifecycle().RotateAsync("issuer", "subject", tenant, installation, old, SecretDirection.Inbound,
            nextOperation, nextValue, default);
        Assert.Equal("active", rotated.State);
        Assert.Equal("CREDENTIAL_INELIGIBLE", (await Read(old)).Reason);
        await AttachTrustAsync();
        var retry = await Lifecycle().RotateAsync("issuer", "subject", tenant, installation, old, SecretDirection.Inbound,
            nextOperation, nextValue, default);
        Assert.Equal("CREDENTIAL_INELIGIBLE", retry.Reason);
        Assert.Null(retry.Reference);
        Assert.Equal("conflict", (await Lifecycle().RotateAsync("issuer", "subject", tenant, installation, old, SecretDirection.Inbound,
            nextOperation, RandomNumberGenerator.GetBytes(32), default)).State);
        var ordinary = await Service().ProvisionAsync("issuer", "subject", tenant, installation,
            SecretDirection.Inbound, nextOperation, nextValue, default);
        Assert.Equal("PROVISION_NOT_FOUND", ordinary.Reason);
        Assert.NotEqual(old, rotated.Reference);
        Assert.Equal(SecretStatus.Success, (await Read(old)).Status);
        Assert.Equal(SecretStatus.Denied, (await Read(rotated.Reference!.Value)).Status);
        Assert.Equal(true, await Sql("SELECT expires_at BETWEEN now()+interval '23 hours 59 minutes' AND now()+interval '24 hours' FROM integration.credential_bindings WHERE reference_id=$1", old.Id));
        await Sql("UPDATE integration.credential_bindings SET expires_at=now() WHERE reference_id=$1", old.Id);
        Assert.Equal(SecretStatus.Denied, (await Read(old)).Status);
        Assert.NotEqual("active", (await new SecretBindingStore(database).LookupInboundAsync(installation, operation.ToString(), default)).Binding?.Status);
    }

    [Fact]
    public async Task RevokedReferenceCannotBeReadAfterRevocation()
    {
        var old = await Active();
        Assert.Equal("revoked", (await Lifecycle().RevokeAsync("issuer", "subject", tenant, installation, old, default)).State);
        var guarded = new SecretLifecycle(database, (_, _, _) => throw new InvalidOperationException(), Service());
        Assert.Equal(SecretStatus.Denied, (await guarded.ReadAsync("issuer", "subject", tenant, installation, old, default)).Status);
        Assert.Equal("revoked", (await Recover(Service())).State);
        Assert.Equal(1L, await Sql("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='secret.binding.revoked'", tenant, old.Id));
    }

    [Fact]
    public async Task OtherTenantCannotRotate()
    {
        var old = await Active();
        var other = Guid.NewGuid();
        await Sql("SELECT platform.create_tenant_with_owner($1,'Other','issuer','subject','test')", other);
        var denied = await Lifecycle().RotateAsync("issuer", "subject", other, installation, old, SecretDirection.Inbound,
            Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), default);
        Assert.Null(denied.Reference);
        Assert.Equal("BINDING_NOT_FOUND", (await Lifecycle().RevokeAsync("issuer", "subject", other, installation, old, default)).Reason);
        await AttachTrustAsync();
        Assert.Equal(SecretStatus.Denied, (await Lifecycle().ReadAsync("issuer", "subject", other, installation, old, default)).Status);
        Assert.Equal(SecretStatus.Success, (await Read(old)).Status);
    }

    [Fact]
    public async Task Publisher_revocation_commits_during_storage_read_and_fences_returned_bytes()
    {
        var reference = await Active();
        await AttachTrustAsync();
        var remoteRead = false;
        var lifecycle = new SecretLifecycle(database, (t,i,d) => new DuringRead(Store(t,i,d), async () =>
        {
            remoteRead = true;
            await Sql("SET lock_timeout='2s'");
            Assert.Equal("PUBLISHER_REVOKED", await Sql("SELECT platform.revoke_publisher('com.example.demo','fixture',gen_random_uuid())"));
        }), Service());
        var result = await lifecycle.ReadAsync("issuer", "subject", tenant, installation, reference, default);
        Assert.True(remoteRead);
        Assert.Equal("CREDENTIAL_INELIGIBLE", result.Reason);
        Assert.True(result.Value.IsEmpty);
        var lookup = await new SecretBindingStore(database).LookupInboundAsync(installation,operation.ToString(),default);
        Assert.Equal("ineligible", lookup.Binding?.Status);
    }

    private sealed class DuringRead(IOperationSecretStore inner, Func<Task> action) : IOperationSecretStore
    {
        public async Task<SecretResult> ReadAsync(SecretReference reference, CancellationToken ct)
        {
            var result = await inner.ReadAsync(reference,ct);
            await action();
            return result;
        }
        public Task<SecretResult> CreateOwnedAsync(SecretReference reference, Guid operation, ReadOnlyMemory<byte> bytes, CancellationToken ct)
            => inner.CreateOwnedAsync(reference,operation,bytes,ct);
    }

    [Fact]
    public async Task OpenWorkPreventsCleanup()
    {
        var old = await Active();
        await Lifecycle().RevokeAsync("issuer", "subject", tenant, installation, old, default);
        Assert.Equal("ineligible", (await Lifecycle().CleanupEligibilityAsync("issuer", "subject", tenant, installation, old, default)).State);
        await Sql("SELECT platform.recover_secret($1,$2,$3,true,$4)", tenant, installation, old.Id, Guid.NewGuid());
        Assert.Equal("eligible", (await Lifecycle().CleanupEligibilityAsync("issuer", "subject", tenant, installation, old, default)).State);
        await Sql("INSERT INTO integration.credential_work_holds(tenant_id,reference_id,work_id) VALUES($1,$2,$3)", tenant, old.Id, Guid.NewGuid());
        Assert.Equal("held", (await Lifecycle().CleanupEligibilityAsync("issuer", "subject", tenant, installation, old, default)).State);
        Assert.Equal(SecretStatus.Success, (await Store(tenant, installation, SecretDirection.Inbound).ReadAsync(old, default)).Status);
    }

    [Fact]
    public async Task OldBackupCannotReactivateRevokedVersion()
    {
        var old = await Active();
        await Sql("CREATE TABLE integration.old_binding AS SELECT * FROM integration.credential_bindings WHERE reference_id=$1", old.Id);
        await Lifecycle().RevokeAsync("issuer", "subject", tenant, installation, old, default);
        // Restore the pre-revocation binding as in an isolated database restore.
        await Sql("DELETE FROM integration.credential_bindings WHERE reference_id=$1", old.Id);
        await Sql("INSERT INTO integration.credential_bindings SELECT * FROM integration.old_binding");
        await Sql("SELECT platform.recover_secret($1,$2,$3,NULL,$4)", tenant, installation, old.Id, Guid.NewGuid());
        Assert.Equal(SecretStatus.Denied, (await Read(old)).Status);
        Assert.NotEqual("active", (await Recover(Service())).State);
        await Sql("SELECT platform.recover_secret($1,$2,$3,true,$4)", tenant, installation, old.Id, Guid.NewGuid());
        Assert.Equal("revoked", (await Recover(Service())).State);
        Assert.Equal(SecretStatus.Denied, (await Read(old)).Status);
        Assert.NotEqual("active", (await new SecretBindingStore(database).LookupInboundAsync(installation, operation.ToString(), default)).Binding?.Status);
    }

    [Fact]
    public async Task ProvisionRejectsShortInboundCredential()
    {
        var rejected = await Provision(Service(), RandomNumberGenerator.GetBytes(31));
        Assert.Equal("PROVISION_INVALID", rejected.Reason);
        Assert.Null(rejected.Reference);
        Assert.Equal(0L, await Sql("SELECT count(*) FROM integration.credential_bindings WHERE operation_id=$1", operation));
    }

    [Fact]
    public async Task LegacyShortInboundCredentialCannotBeReadDuringOverlap()
    {
        var weak = RandomNumberGenerator.GetBytes(1);
        var legacy = SecretReference.Create();
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData(tenant.ToByteArray());
        hmac.AppendData(operation.ToByteArray());
        hmac.AppendData(weak);
        await Sql("""
            INSERT INTO integration.credential_bindings(tenant_id,installation_id,direction,key_id,reference_id,status,operation_id,payload_mac)
            VALUES($1,$2,'inbound',$3,$4,'active',$5,$6)
            """, tenant, installation, operation.ToString(), legacy.Id, operation, hmac.GetHashAndReset());
        Assert.Equal(SecretStatus.Success, (await Store(tenant, installation, SecretDirection.Inbound)
            .CreateOwnedAsync(legacy, operation, weak, default)).Status);
        Assert.Equal("active", (await Lifecycle().RotateAsync("issuer", "subject", tenant, installation, legacy,
            SecretDirection.Inbound, Guid.NewGuid(), value, default)).State);
        await AttachTrustAsync();
        Assert.Equal("CREDENTIAL_KEY_TOO_SHORT", (await Read(legacy)).Reason);
    }

    [Fact]
    public async Task LostPredecessorClosesVerifiedSuccessor()
    {
        var old = await Active();
        var next = Guid.NewGuid();
        var interrupted = Service((t, i, d) => new AfterWrite(Store(t, i, d), async () =>
            Assert.Equal("revoked", (await Lifecycle().RevokeAsync("issuer", "subject", tenant, installation, old, default)).State)));
        var lifecycle = new SecretLifecycle(database, Store, interrupted);
        var result = await lifecycle.RotateAsync("issuer", "subject", tenant, installation, old, SecretDirection.Inbound, next, value, default);
        Assert.Equal("ROTATION_PREDECESSOR_LOST", result.Reason);
        Assert.Equal("quarantined", result.State);
        Assert.Equal("quarantined", await Sql("SELECT status FROM integration.credential_bindings WHERE operation_id=$1", next));
        Assert.Equal(1L, await Sql("SELECT count(*) FROM audit.entries WHERE correlation_id=$1 AND action='secret.binding.quarantined'", result.CorrelationId.ToString()));
        var retry = await Lifecycle().RotateAsync("issuer", "subject", tenant, installation, old, SecretDirection.Inbound, next, value, default);
        Assert.Equal("quarantined", retry.State);
    }

    [Fact]
    public async Task InterruptedRotationResumesOnlyThroughItsOwnRetryOrReconciliation()
    {
        var previous = await Active();
        var next = Guid.NewGuid();
        var lostResponse = Service((t, i, d) => new AfterWrite(Store(t, i, d),
            () => Task.FromException(new HttpRequestException())));
        var pending = await new SecretLifecycle(database, Store, lostResponse).RotateAsync("issuer", "subject",
            tenant, installation, previous, SecretDirection.Inbound, next, value, default);
        Assert.Equal("reconcile", pending.State);
        var rejected = await Service().ProvisionAsync("issuer", "subject", tenant, installation,
            SecretDirection.Inbound, next, value, default);
        Assert.Equal("PROVISION_NOT_FOUND", rejected.Reason);
        Assert.Equal(true, await Sql("SELECT expires_at IS NULL FROM integration.credential_bindings WHERE reference_id=$1", previous.Id));
        var resumed = await new SecretReconciler(Service()).ReconcileAsync("issuer", "subject", tenant,
            installation, SecretDirection.Inbound, next, default);
        Assert.Equal("active", resumed.State);
        Assert.Equal(true, await Sql("SELECT expires_at IS NOT NULL FROM integration.credential_bindings WHERE reference_id=$1", previous.Id));
    }

    private sealed class AfterWrite(IOperationSecretStore store, Func<Task> after) : IOperationSecretStore
    {
        public Task<SecretResult> ReadAsync(SecretReference reference, CancellationToken ct) => store.ReadAsync(reference, ct);
        public async Task<SecretResult> CreateOwnedAsync(SecretReference reference, Guid operation, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            var result = await store.CreateOwnedAsync(reference, operation, bytes, ct);
            await after();
            return result;
        }
    }

    [Fact]
    public async Task RotationReplayReportsExpiredSuccessor()
    {
        var first = await Active();
        var secondOp = Guid.NewGuid();
        var second = (await Lifecycle().RotateAsync("issuer", "subject", tenant, installation, first,
            SecretDirection.Inbound, secondOp, value, default)).Reference!.Value;
        Assert.Equal("active", (await Lifecycle().RotateAsync("issuer", "subject", tenant, installation, second,
            SecretDirection.Inbound, Guid.NewGuid(), value, default)).State);
        await Sql("UPDATE integration.credential_bindings SET expires_at=now() WHERE reference_id=$1", second.Id);
        var replay = await Lifecycle().RotateAsync("issuer", "subject", tenant, installation, first,
            SecretDirection.Inbound, secondOp, value, default);
        Assert.Equal("expired", replay.State);
        Assert.Equal("CREDENTIAL_EXPIRED", replay.Reason);
        Assert.Null(replay.Reference);
    }
}
