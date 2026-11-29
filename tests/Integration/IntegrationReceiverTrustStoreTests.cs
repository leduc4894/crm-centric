using System.Data;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Infrastructure.Integration;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class IntegrationReceiverTrustStoreTests : IAsyncLifetime
{
    private readonly PostgresFixture db=new(durableCommits:true);
    private NpgsqlConnection owner=null!; private PlatformDbContext context=null!;
    public async Task InitializeAsync()
    {
        await db.InitializeAsync(); owner=new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        context=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        await context.Database.MigrateAsync(); await DatabaseRoleGrants.ApplyAsync(owner,db.ApplicationRole,default);
    }
    public async Task DisposeAsync() { await context.DisposeAsync(); await owner.DisposeAsync(); await db.DisposeAsync(); }
    private static byte[] Snapshot(string status="active")
    {
        var receiver=Guid.NewGuid();
        return JsonSerializer.SerializeToUtf8Bytes(new { receivers=new[] { new { id=receiver,certificateSha256=new string('a',64),status } },bindings=new[] { new { issuer="https://issuer.example/",clientId="module-client",audience="receiver",receiverId=receiver,tenantId=Guid.NewGuid(),installationId=Guid.NewGuid(),generationId=Guid.NewGuid(),scopes=new[] { "demo.read" },status="active" } } });
    }
    [Theory]
    [InlineData("tenantId")]
    [InlineData("installationId")]
    [InlineData("generationId")]
    public async Task Removed_issuer_client_cannot_be_reassigned_to_another_installation(string changed)
    {
        var initial=JsonNode.Parse(Snapshot())!.AsObject();
        byte[] Bytes(JsonObject value) => Encoding.UTF8.GetBytes(value.ToJsonString());
        Assert.Equal(1L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,Bytes(initial),0,Guid.NewGuid(),default));
        var removed=initial.DeepClone().AsObject(); removed["bindings"]=new JsonArray();
        Assert.Equal(2L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,Bytes(removed),1,Guid.NewGuid(),default));
        var reassigned=initial.DeepClone().AsObject();
        reassigned["bindings"]![0]![changed]=Guid.NewGuid().ToString("D");
        await Assert.ThrowsAsync<PostgresException>(() => IntegrationReceiverTrustStore.ReplaceAsync(owner,Bytes(reassigned),2,Guid.NewGuid(),default));
        Assert.Equal(2L,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
        Assert.Equal(3L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,Bytes(initial),2,Guid.NewGuid(),default));
        var tenantId=Guid.Parse(initial["bindings"]![0]!["tenantId"]!.GetValue<string>());
        await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',@tenant,false)",owner)) { set.Parameters.AddWithValue("tenant",tenantId.ToString("D")); await set.ExecuteScalarAsync(); }
        await using (var count=new NpgsqlCommand("SELECT count(*) FROM platform.integration_receiver_client_owners",owner)) Assert.Equal(1L,await count.ExecuteScalarAsync());
        await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',@tenant,false)",owner)) { set.Parameters.AddWithValue("tenant",Guid.NewGuid().ToString("D")); await set.ExecuteScalarAsync(); }
        await using (var count=new NpgsqlCommand("SELECT count(*) FROM platform.integration_receiver_client_owners",owner)) Assert.Equal(0L,await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Ownership_migration_rejects_conflicting_historical_bindings_without_losing_history()
    {
        var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261128620000_IntegrationAuthorizationCertificateExpiry");
        var initial=JsonNode.Parse(Snapshot())!.AsObject();
        byte[] Bytes(JsonObject value) => Encoding.UTF8.GetBytes(value.ToJsonString());
        Assert.Equal(1L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,Bytes(initial),0,Guid.NewGuid(),default));
        var reassigned=initial.DeepClone().AsObject();
        reassigned["bindings"]![0]!["tenantId"]=Guid.NewGuid().ToString("D");
        Assert.Equal(2L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,Bytes(reassigned),1,Guid.NewGuid(),default));
        var error=await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync());
        Assert.Contains("INTEGRATION_CLIENT_OWNERSHIP_CONFLICT",error.MessageText);
        await using var count=new NpgsqlCommand("SELECT count(*) FROM platform.integration_receiver_trust_history",owner);
        Assert.Equal(2L,await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Ownership_downgrade_refuses_orphaned_owner_rows_and_keeps_rls_forced()
    {
        var tenant=Guid.NewGuid();
        await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',@tenant,false)",owner)) { set.Parameters.AddWithValue("tenant",tenant.ToString("D")); await set.ExecuteScalarAsync(); }
        await using (var insert=new NpgsqlCommand("INSERT INTO platform.integration_receiver_client_owners(identity_hash,issuer,client_id,tenant_id,installation_id,generation_id) VALUES(@hash,'https://issuer.example/','client',@tenant,@installation,@generation)",owner))
        {
            insert.Parameters.AddWithValue("hash",new byte[32]); insert.Parameters.AddWithValue("tenant",tenant);
            insert.Parameters.AddWithValue("installation",Guid.NewGuid()); insert.Parameters.AddWithValue("generation",Guid.NewGuid()); await insert.ExecuteNonQueryAsync();
        }
        var error=await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128620000_IntegrationAuthorizationCertificateExpiry"));
        Assert.Contains("receiver client ownership exists",error.MessageText);
        await using var rls=new NpgsqlCommand("SELECT relforcerowsecurity FROM pg_class WHERE oid='platform.integration_receiver_client_owners'::regclass",owner);
        Assert.Equal(true,await rls.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Concurrent_client_reassignment_cannot_race_the_first_binding()
    {
        var initial=JsonNode.Parse(Snapshot())!.AsObject();
        var reassigned=initial.DeepClone().AsObject(); reassigned["bindings"]![0]!["generationId"]=Guid.NewGuid().ToString("D");
        var firstBytes=Encoding.UTF8.GetBytes(initial.ToJsonString()); var secondBytes=Encoding.UTF8.GetBytes(reassigned.ToJsonString());
        await using var first=new NpgsqlConnection(db.MigrationConnectionString); await first.OpenAsync();
        await using var second=new NpgsqlConnection(db.MigrationConnectionString); await second.OpenAsync();
        await using var transaction=await first.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using (var command=new NpgsqlCommand("SELECT platform.replace_integration_receiver_trust(@snapshot,0,@correlation)",first,transaction))
        {
            command.Parameters.AddWithValue("snapshot",firstBytes); command.Parameters.AddWithValue("correlation",Guid.NewGuid());
            Assert.Equal(1L,await command.ExecuteScalarAsync());
        }
        var contender=IntegrationReceiverTrustStore.ReplaceAsync(second,secondBytes,0,Guid.NewGuid(),default);
        Assert.NotSame(contender,await Task.WhenAny(contender,Task.Delay(250)));
        await transaction.CommitAsync(); Assert.Null(await contender.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<PostgresException>(() => IntegrationReceiverTrustStore.ReplaceAsync(second,secondBytes,1,Guid.NewGuid(),default));
        Assert.Equal(1L,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
    }

    [Fact]
    public async Task Operator_command_updates_receiver_trust_once_and_rejects_stale_revision()
    {
        var path=Path.Combine(Path.GetTempPath(),"crm-receiver-policy-"+Guid.NewGuid().ToString("N")+".json");
        try
        {
            using var snapshot=JsonDocument.Parse(Snapshot());
            await File.WriteAllBytesAsync(path,JsonSerializer.SerializeToUtf8Bytes(new { expectedRevision=0,trust=snapshot.RootElement }));
            var first=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--receiver-trust",path]);
            Assert.Equal(0,first.ExitCode);
            Assert.Equal(1L,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
            var stale=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--receiver-trust",path]);
            Assert.NotEqual(0,stale.ExitCode);
            Assert.Equal(1L,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
        }
        finally { File.Delete(path); }
    }
    [Fact]
    public async Task Operator_update_is_validated_versioned_and_private()
    {
        Assert.Null(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default));
        Assert.Equal(1L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,Snapshot(),0,Guid.NewGuid(),default));
        var first=await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default); Assert.NotNull(first); Assert.Equal(1,first.Revision);
        Assert.Null(await IntegrationReceiverTrustStore.ReplaceAsync(owner,Snapshot(),0,Guid.NewGuid(),default));
        await Assert.ThrowsAsync<InvalidDataException>(() => IntegrationReceiverTrustStore.ReplaceAsync(owner,Encoding.UTF8.GetBytes("{}"),1,Guid.NewGuid(),default));
        Assert.Equal(1L,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        var denied=await Assert.ThrowsAsync<PostgresException>(() => IntegrationReceiverTrustStore.ReadCandidateAsync(app,default));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
        await using var admin=new NpgsqlConnection(db.AdminConnectionString); await admin.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => IntegrationReceiverTrustStore.ReplaceAsync(admin,Snapshot(),1,Guid.NewGuid(),default));
    }
    [Fact]
    public async Task Locked_reader_serializes_operator_change_and_observes_new_revision()
    {
        var initial=Snapshot(); var revoked=JsonNode.Parse(initial)!.AsObject(); revoked["receivers"]![0]!["status"]="revoked";
        Assert.Equal(1L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,initial,0,Guid.NewGuid(),default));
        await using var reader=new NpgsqlConnection(db.MigrationConnectionString); await reader.OpenAsync();
        await using var writer=new NpgsqlConnection(db.MigrationConnectionString); await writer.OpenAsync();
        await using var tx=await reader.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var current=await IntegrationReceiverTrustStore.ReadLockedAsync(reader,tx,default); Assert.NotNull(current); Assert.Equal(1,current.Revision);
        var update=IntegrationReceiverTrustStore.ReplaceAsync(writer,Encoding.UTF8.GetBytes(revoked.ToJsonString()),1,Guid.NewGuid(),default);
        Assert.NotSame(update,await Task.WhenAny(update,Task.Delay(250)));
        await tx.CommitAsync(); Assert.Equal(2L,await update.WaitAsync(TimeSpan.FromSeconds(5)));
        var next=await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default); Assert.NotNull(next); Assert.Equal(2,next.Revision); Assert.False(next.Snapshot.Receivers[0].Active);
    }
    [Fact]
    public async Task Lost_commit_acknowledgement_is_unknown_and_retry_preserves_one_revision()
    {
        var options=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString) { SslMode=SslMode.Disable,Pooling=false };
        await using var proxy=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port);
        options.Host="127.0.0.1"; options.Port=proxy.Port;
        await using var uncertain=new NpgsqlConnection(options.ConnectionString); await uncertain.OpenAsync();
        var payload=Snapshot(); var correlation=Guid.NewGuid(); proxy.DropNextCommitAcknowledgement();
        var error=await Assert.ThrowsAsync<BootstrapProcessingException>(() => IntegrationReceiverTrustStore.ReplaceAsync(uncertain,payload,0,correlation,default));
        Assert.Equal("INSTALL_COMMIT_UNKNOWN",error.Reason); Assert.Equal(correlation,error.CorrelationId); Assert.True(proxy.DroppedCommit);
        Assert.Null(await IntegrationReceiverTrustStore.ReplaceAsync(owner,payload,0,Guid.NewGuid(),default));
        Assert.Equal(1L,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
        var blocked=await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128590000_IntegrationAuthorizationNotBefore"));
        Assert.Contains("forward fix",blocked.MessageText);
    }
    [Fact]
    public async Task Readiness_rejects_public_execution_and_application_table_access()
    {
        await using (var grant=new NpgsqlCommand("GRANT EXECUTE ON FUNCTION platform.lock_integration_receiver_trust() TO PUBLIC",owner)) await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await using (var revoke=new NpgsqlCommand("REVOKE EXECUTE ON FUNCTION platform.lock_integration_receiver_trust() FROM PUBLIC",owner)) await revoke.ExecuteNonQueryAsync();
        await using (var grant=new NpgsqlCommand($"GRANT SELECT ON platform.integration_receiver_trust_head TO {PostgresFixture.Quote(db.ApplicationRole)}",owner)) await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await using (var revoke=new NpgsqlCommand($"REVOKE SELECT ON platform.integration_receiver_trust_head FROM {PostgresFixture.Quote(db.ApplicationRole)}",owner)) await revoke.ExecuteNonQueryAsync();
        await using (var disable=new NpgsqlCommand("ALTER TABLE platform.integration_receiver_trust_history DISABLE TRIGGER integration_receiver_client_ownership_guard",owner)) await disable.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await using (var enable=new NpgsqlCommand("ALTER TABLE platform.integration_receiver_trust_history ENABLE ALWAYS TRIGGER integration_receiver_client_ownership_guard",owner)) await enable.ExecuteNonQueryAsync();
        await using (var grant=new NpgsqlCommand($"GRANT SELECT ON platform.integration_receiver_client_owners TO {PostgresFixture.Quote(db.ApplicationRole)}",owner)) await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }
}
