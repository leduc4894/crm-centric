using Integration.Fixtures;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class VaultReplayFenceTests
{
    [Fact]
    public async Task Vault_clock_evidence_is_request_bound_single_use_and_expires()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync();
        var token=await vault.CreateReplayWriterAsync();
        using var store=new VaultKv2SecretStore(vault.Endpoint,"fixture",token,allowInsecureLoopback:true);
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid();
        var evidence=await store.ReserveAuthorizationCheckWithTimeAsync(receiver,check,default);
        Assert.NotNull(evidence);
        Assert.False(evidence.TryTake(Guid.NewGuid(),check,DateTimeOffset.UtcNow));
        Assert.False(evidence.TryTake(receiver,check,DateTimeOffset.UtcNow));
        var fresh=await store.ReserveAuthorizationCheckWithTimeAsync(receiver,Guid.NewGuid(),default);
        Assert.NotNull(fresh);
        Assert.False(fresh.TryTake(receiver,fresh.CheckId,DateTimeOffset.UtcNow.AddMinutes(1)));
        var lastCheck=Guid.NewGuid();
        var last=await store.ReserveAuthorizationCheckWithTimeAsync(receiver,lastCheck,default);
        Assert.NotNull(last);
        Assert.False(last.IsFreshForCommit(DateTimeOffset.UtcNow));
        Assert.True(last.TryTake(receiver,lastCheck,DateTimeOffset.UtcNow));
        Assert.True(last.IsFreshForCommit(DateTimeOffset.UtcNow));
        Assert.False(last.IsFreshForCommit(DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.False(last.TryTake(receiver,lastCheck,DateTimeOffset.UtcNow));
    }
    [Fact]
    public async Task Replay_writer_cannot_delete_its_reservation_metadata()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync();
        var token=await vault.CreateReplayWriterAsync();
        using var store=new VaultKv2SecretStore(vault.Endpoint,"fixture",token,allowInsecureLoopback:true);
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid();
        Assert.Equal(VaultCreateResult.Created,await store.ReserveAuthorizationCheckAsync(receiver,check,default));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden,await vault.DeleteReplayMetadataAsync(token,receiver,check));
        Assert.Equal(VaultCreateResult.Rejected,await store.ReserveAuthorizationCheckAsync(receiver,check,default));
    }

    [Fact]
    public async Task Independent_vault_reservation_rejects_duplicates_and_uncertain_writes()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync();
        using var store=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid();
        var results=await Task.WhenAll(Enumerable.Range(0,8).Select(_ => store.ReserveAuthorizationCheckAsync(receiver,check,default)));
        Assert.Single(results.Where(result => result==VaultCreateResult.Created));
        Assert.Equal(7,results.Count(result => result==VaultCreateResult.Rejected));
        Assert.Equal(VaultCreateResult.Created,await store.ReserveAuthorizationCheckAsync(Guid.NewGuid(),check,default));
        Assert.Equal(VaultCreateResult.Rejected,await store.ReserveAuthorizationCheckAsync(receiver,check,default));
        var uncertain=Guid.NewGuid();
        await using (var proxy=new VaultKv2SecretStoreTests.DropVaultResponseProxy(vault.Endpoint.Port))
        using (var indirect=new VaultKv2SecretStore(proxy.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true))
        {
            var error=await Assert.ThrowsAsync<VaultSecretException>(() => indirect.ReserveAuthorizationCheckAsync(receiver,uncertain,default));
            Assert.Equal("VAULT_REPLAY_UNKNOWN",error.Reason);
            Assert.True(await proxy.ResponseObserved.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        Assert.Equal(VaultCreateResult.Rejected,await store.ReserveAuthorizationCheckAsync(receiver,uncertain,default));
        await Assert.ThrowsAsync<VaultSecretException>(() => store.ReserveAuthorizationCheckAsync(Guid.Empty,check,default));
        await Assert.ThrowsAsync<VaultSecretException>(() => store.ReserveAuthorizationCheckAsync(receiver,Guid.Empty,default));
    }
}
