using Integration.Fixtures;
using Npgsql;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class VaultReplayFenceTests
{
    [Fact]
    public async Task Independent_replay_witness_denies_check_after_vault_raft_rollback()
    {
        await using var primary=new VaultFixture();
        await using var independent=new VaultFixture();
        await Task.WhenAll(primary.StartAsync(raft:true),independent.StartAsync(raft:true));
        using var local=new VaultKv2SecretStore(primary.Endpoint,"fixture",await primary.CreateReplayWriterAsync(),allowInsecureLoopback:true);
        var witnessToken=await independent.CreateReplayWriterAsync();
        using var witness=new VaultKv2SecretStore(independent.Endpoint,"fixture",witnessToken,allowInsecureLoopback:true);
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid();
        var snapshot=await primary.RaftSnapshotAsync();
        try
        {
            var pinned=new VaultReplayWitness(witness,primary.ClusterId,independent.ClusterId,await local.ReadProviderPinAsync(default),await witness.ReadProviderPinAsync(default));
            Task<VaultReplayTimeEvidence?> Reserve(Guid key) => local.ReserveWitnessedAuthorizationCheckAsync(pinned,receiver,key,default);
            Assert.Null(await local.ReserveWitnessedAuthorizationCheckAsync(pinned with { IndependentCluster=primary.ClusterId },receiver,check,default));
            Assert.Null(await local.ReserveWitnessedAuthorizationCheckAsync(pinned with { IndependentCluster=Guid.NewGuid() },receiver,check,default));
            Assert.Null(await local.ReserveWitnessedAuthorizationCheckAsync(pinned with { IndependentPin=pinned.PrimaryPin },receiver,check,default));
            var concurrent=await Task.WhenAll(Reserve(check),Reserve(check));
            var accepted=Assert.Single(concurrent,x=>x is not null)!;
            Assert.True(accepted.TryTake(receiver,check,DateTimeOffset.UtcNow));
            Assert.False(accepted.TryTake(receiver,check,DateTimeOffset.UtcNow));
            await primary.RestoreRaftSnapshotAsync(snapshot,receiver,check);
            Assert.Null(await Reserve(check));
            // The primary now accepts this exact key in isolation. The witness already consumed it.
            Assert.Equal(VaultCreateResult.Created,await local.ReserveAuthorizationCheckAsync(receiver,check,default));
            Assert.NotNull(await Reserve(Guid.NewGuid()));
            // Drop the response to an actual successful witness CAS. The coordinator has
            // no receipt and its subsequent paired retry must leave primary untouched.
            var uncertain=Guid.NewGuid();
            await using (var proxy=new VaultKv2SecretStoreTests.DropVaultResponseProxy(independent.Endpoint.Port))
            using (var interrupted=new VaultKv2SecretStore(proxy.Endpoint,"fixture",witnessToken,allowInsecureLoopback:true))
            {
                var lost=await Assert.ThrowsAsync<VaultSecretException>(()=>interrupted.ReserveAuthorizationCheckAsync(receiver,uncertain,default));
                Assert.Equal("VAULT_REPLAY_UNKNOWN",lost.Reason);
                Assert.True(await proxy.ResponseObserved.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            Assert.Null(await Reserve(uncertain));
            Assert.Equal(VaultCreateResult.Created,await local.ReserveAuthorizationCheckAsync(receiver,uncertain,default));
            await independent.SetSealedAsync(true);
            var outage=Guid.NewGuid();
            var unknown=await Assert.ThrowsAsync<VaultSecretException>(()=>Reserve(outage));
            Assert.NotEqual(Guid.Empty,unknown.CorrelationId);
            Assert.Equal(VaultCreateResult.Created,await local.ReserveAuthorizationCheckAsync(receiver,outage,default));
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(snapshot); }
    }

    [Fact]
    public async Task Replay_writer_policy_rejects_root_and_accepts_narrow_create_only_profile()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync();
        using var root=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
        using var writer=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateReplayWriterAsync(),allowInsecureLoopback:true);
        using var unsafeWriter=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateReplayWriterAsync(canDeleteMetadata:true),allowInsecureLoopback:true);
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid();
        Assert.False(await root.ReplayPolicyIsSafeAsync(receiver,check,default));
        Assert.True(await writer.ReplayPolicyIsSafeAsync(receiver,check,default));
        Assert.False(await unsafeWriter.ReplayPolicyIsSafeAsync(receiver,check,default));
    }

    [Fact]
    public async Task Gate_identity_can_read_recovery_barrier_and_reserve_without_mutating_metadata()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync(); var epoch=Guid.NewGuid();
        await vault.SetRecoveryBarrierAsync(epoch,"open");
        using var gate=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateGateVaultIdentityAsync(),allowInsecureLoopback:true);
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid();
        Assert.True(await gate.RecoveryBarrierMatchesAsync(epoch,1,default));
        Assert.True(await gate.ReplayPolicyIsSafeAsync(receiver,check,default));
        Assert.NotNull(await gate.ReserveAuthorizationCheckWithTimeAsync(receiver,check,default));
        Assert.Null(await gate.ReserveAuthorizationCheckWithTimeAsync(receiver,check,default));
        await vault.SetRecoveryBarrierAsync(epoch,"blocked");
        Assert.False(await gate.RecoveryBarrierMatchesAsync(epoch,1,default));
    }

    [Fact]
    public async Task Vault_reservation_survives_restoring_an_older_separate_database_snapshot()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync();
        await using var db=new PostgresFixture(durableCommits:true); await db.InitializeAsync();
        var token=await vault.CreateReplayWriterAsync();
        using var store=new VaultKv2SecretStore(vault.Endpoint,"fixture",token,allowInsecureLoopback:true);
        var target=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Pooling=false };
        var server=new NpgsqlConnectionStringBuilder(db.Container.GetConnectionString()) { Pooling=false };
        var snapshot="snapshot_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(server.ConnectionString); await admin.OpenAsync();
        await using (var connection=new NpgsqlConnection(target.ConnectionString))
        {
            await connection.OpenAsync();
            await using var setup=new NpgsqlCommand("CREATE TABLE replay_restore_fixture(check_id uuid PRIMARY KEY)",connection);
            await setup.ExecuteNonQueryAsync();
        }
        NpgsqlConnection.ClearAllPools();
        await using (var backup=new NpgsqlCommand($"CREATE DATABASE {PostgresFixture.Quote(snapshot)} TEMPLATE {PostgresFixture.Quote(db.DatabaseName)}",admin)) await backup.ExecuteNonQueryAsync();
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid();
        await using (var connection=new NpgsqlConnection(target.ConnectionString))
        {
            await connection.OpenAsync();
            await using var write=new NpgsqlCommand("INSERT INTO replay_restore_fixture VALUES ($1)",connection);
            write.Parameters.AddWithValue(check); await write.ExecuteNonQueryAsync();
        }
        Assert.Equal(VaultCreateResult.Created,await store.ReserveAuthorizationCheckAsync(receiver,check,default));
        await using (var drop=new NpgsqlCommand($"DROP DATABASE {PostgresFixture.Quote(db.DatabaseName)}",admin)) await drop.ExecuteNonQueryAsync();
        await using (var restore=new NpgsqlCommand($"CREATE DATABASE {PostgresFixture.Quote(db.DatabaseName)} TEMPLATE {PostgresFixture.Quote(snapshot)}",admin)) await restore.ExecuteNonQueryAsync();
        await using (var connection=new NpgsqlConnection(target.ConnectionString))
        {
            await connection.OpenAsync();
            await using var read=new NpgsqlCommand("SELECT count(*) FROM replay_restore_fixture WHERE check_id=$1",connection);
            read.Parameters.AddWithValue(check); Assert.Equal(0L,await read.ExecuteScalarAsync());
        }
        Assert.Equal(VaultCreateResult.Rejected,await store.ReserveAuthorizationCheckAsync(receiver,check,default));
    }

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
