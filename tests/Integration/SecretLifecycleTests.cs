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
        var retry = await Lifecycle().RotateAsync("issuer", "subject", tenant, installation, old, SecretDirection.Inbound,
            nextOperation, nextValue, default);
        Assert.Equal(rotated.Reference, retry.Reference);
        Assert.Equal("conflict", (await Lifecycle().RotateAsync("issuer", "subject", tenant, installation, old, SecretDirection.Inbound,
            nextOperation, RandomNumberGenerator.GetBytes(32), default)).State);
        Assert.NotEqual(old, rotated.Reference);
        Assert.Equal(SecretStatus.Success, (await Read(old)).Status);
        Assert.Equal(SecretStatus.Success, (await Read(rotated.Reference!.Value)).Status);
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
        Assert.Equal(SecretStatus.Denied, (await Lifecycle().ReadAsync("issuer", "subject", other, installation, old, default)).Status);
        Assert.Equal(SecretStatus.Success, (await Read(old)).Status);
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
}
