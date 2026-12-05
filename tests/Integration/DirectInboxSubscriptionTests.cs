using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectInboxSubscriptionTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task New_connection_gets_empty_revision_and_subscription_mutations_bump_it()
    {
        var id=await NewConnection(); var workflow=Guid.NewGuid();
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        await using (var tx=await c.BeginTransactionAsync())
        {
            await Tenant(c,tx); Assert.Equal(1L,await Revision(c,tx,id)); await Catalog(c,tx,id);
            await using var insert=new NpgsqlCommand("INSERT INTO integration.direct_event_subscriptions(tenant_id,connection_id,schema_version,workflow_id,workflow_version) VALUES($1,$2,1,$3,1)",c,tx);
            foreach(var x in new object[]{tenant,id,workflow}) insert.Parameters.AddWithValue(x); await insert.ExecuteNonQueryAsync();
            Assert.Equal(2L,await Revision(c,tx,id)); await tx.CommitAsync();
        }
        await using (var tx=await c.BeginTransactionAsync())
        {
            await Tenant(c,tx); await using var delete=new NpgsqlCommand("DELETE FROM integration.direct_event_subscriptions WHERE tenant_id=$1 AND connection_id=$2",c,tx);
            delete.Parameters.AddWithValue(tenant);delete.Parameters.AddWithValue(id);await delete.ExecuteNonQueryAsync();
            Assert.Equal(3L,await Revision(c,tx,id)); await tx.CommitAsync();
        }
        await using (var tx=await c.BeginTransactionAsync())
        {
            await Tenant(c,tx); await using var unsafeUpdate=new NpgsqlCommand("UPDATE integration.direct_event_subscription_revision SET revision=1 WHERE tenant_id=$1 AND connection_id=$2",c,tx);
            unsafeUpdate.Parameters.AddWithValue(tenant);unsafeUpdate.Parameters.AddWithValue(id);
            await Assert.ThrowsAsync<PostgresException>(()=>unsafeUpdate.ExecuteNonQueryAsync());
        }
    }

    [Fact]
    public async Task Concurrent_subscription_update_and_admission_snapshot_the_complete_new_revision()
    {
        var id=await NewConnection();var operation=Guid.NewGuid();var workflow=Guid.NewGuid();var inbox=Guid.NewGuid();
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();
        await using(var tx=await owner.BeginTransactionAsync())
        {
            await Tenant(owner,tx);await Catalog(owner,tx,id);
            foreach(var sql in new[]{"UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2", "INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,gen_random_uuid(),'test','test','inbound-hmac',decode(repeat('00',32),'hex'),1,'published')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,'synthetic','active')"})
            {await using var cmd=new NpgsqlCommand(sql,owner,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(id);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(operation);await cmd.ExecuteNonQueryAsync();}
            await tx.CommitAsync();
        }
        var emptyInbox=Guid.NewGuid();
        await using(var empty=await owner.BeginTransactionAsync())
        {
            await Tenant(owner,empty);
            await using var submit=new NpgsqlCommand("SELECT status FROM integration.admit_direct_inbox($1,$2,$3,1,$4,$5,$6,1,'vault:v1:synthetic')",owner,empty);
            foreach(var x in new object[]{tenant,id,operation,emptyInbox,Enumerable.Repeat((byte)3,32).ToArray(),new byte[32]})submit.Parameters.AddWithValue(x);
            Assert.Equal("accepted",await submit.ExecuteScalarAsync());
            await using var state=new NpgsqlCommand("SELECT delivery_status,(SELECT count(*) FROM integration.direct_event_work w WHERE (w.tenant_id,w.inbox_id)=(i.tenant_id,i.id)) FROM integration.direct_event_inbox i WHERE (i.tenant_id,i.id)=($1,$2)",owner,empty);
            state.Parameters.AddWithValue(tenant);state.Parameters.AddWithValue(emptyInbox);await using(var rows=await state.ExecuteReaderAsync()){Assert.True(await rows.ReadAsync());Assert.Equal("no_subscription",rows.GetString(0));Assert.Equal(0L,rows.GetInt64(1));}await empty.CommitAsync();
        }
        await using var writing=await owner.BeginTransactionAsync(); await Tenant(owner,writing);
        await using(var insert=new NpgsqlCommand("INSERT INTO integration.direct_event_subscriptions(tenant_id,connection_id,schema_version,workflow_id,workflow_version) VALUES($1,$2,1,$3,1)",owner,writing))
        {foreach(var x in new object[]{tenant,id,workflow})insert.Parameters.AddWithValue(x);await insert.ExecuteNonQueryAsync();}
        await using var second=new NpgsqlConnection(db.MigrationConnectionString);await second.OpenAsync();await using var admission=await second.BeginTransactionAsync();await Tenant(second,admission);
        await using var admit=new NpgsqlCommand("SELECT status FROM integration.admit_direct_inbox($1,$2,$3,1,$4,$5,$6,1,'vault:v1:synthetic')",second,admission);
        foreach(var x in new object[]{tenant,id,operation,inbox,new byte[32],new byte[32]})admit.Parameters.AddWithValue(x);
        var pending=admit.ExecuteScalarAsync();
        await using var observer=new NpgsqlConnection(db.MigrationConnectionString);await observer.OpenAsync();
        var deadline=DateTime.UtcNow.AddSeconds(10);var blocked=false;
        while(DateTime.UtcNow<deadline){await using var a=new NpgsqlCommand("SELECT wait_event_type='Lock' FROM pg_stat_activity WHERE pid=$1",observer);a.Parameters.AddWithValue(second.ProcessID);blocked=(await a.ExecuteScalarAsync()) is true;if(blocked)break;Assert.False(pending.IsCompleted);await Task.Delay(20);}
        Assert.True(blocked,"Admission did not wait on subscription writer.");await writing.CommitAsync();
        Assert.Equal("accepted",await pending.WaitAsync(TimeSpan.FromSeconds(10)));await admission.CommitAsync();
        await using var verify=await observer.BeginTransactionAsync();await Tenant(observer,verify);
        await using(var historical=new NpgsqlCommand("SELECT i.delivery_status,i.subscription_revision,(SELECT count(*) FROM integration.direct_event_work w WHERE (w.tenant_id,w.inbox_id)=(i.tenant_id,i.id)) FROM integration.direct_event_inbox i WHERE (i.tenant_id,i.id)=($1,$2)",observer,verify))
        {
            historical.Parameters.AddWithValue(tenant);historical.Parameters.AddWithValue(emptyInbox);
            await using var rows=await historical.ExecuteReaderAsync();Assert.True(await rows.ReadAsync());
            Assert.Equal("no_subscription",rows.GetString(0));Assert.Equal(1L,rows.GetInt64(1));Assert.Equal(0L,rows.GetInt64(2));
        }
        await using var check=new NpgsqlCommand("SELECT i.subscription_revision,(SELECT count(*) FROM integration.direct_event_work w WHERE (w.tenant_id,w.inbox_id)=(i.tenant_id,i.id)) FROM integration.direct_event_inbox i WHERE (i.tenant_id,i.id)=($1,$2)",observer,verify);
        check.Parameters.AddWithValue(tenant);check.Parameters.AddWithValue(inbox);await using var reader=await check.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal(2L,reader.GetInt64(0));Assert.Equal(1L,reader.GetInt64(1));
    }

    [Fact]
    public async Task Admission_before_subscription_change_keeps_the_old_empty_snapshot()
    {
        var id=await NewConnection();var operation=Guid.NewGuid();var workflow=Guid.NewGuid();var inbox=Guid.NewGuid();
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();
        await using(var setup=await owner.BeginTransactionAsync())
        {
            await Tenant(owner,setup);await Catalog(owner,setup,id);
            foreach(var sql in new[]{"UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2", "INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,gen_random_uuid(),'test','test','inbound-hmac',decode(repeat('00',32),'hex'),1,'published')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,'synthetic','active')"})
            {await using var cmd=new NpgsqlCommand(sql,owner,setup);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(id);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(operation);await cmd.ExecuteNonQueryAsync();}
            await setup.CommitAsync();
        }
        await using var admission=await owner.BeginTransactionAsync();await Tenant(owner,admission);
        await using(var admit=new NpgsqlCommand("SELECT status FROM integration.admit_direct_inbox($1,$2,$3,1,$4,$5,$6,1,'vault:v1:synthetic')",owner,admission))
        {foreach(var x in new object[]{tenant,id,operation,inbox,new byte[32],new byte[32]})admit.Parameters.AddWithValue(x);Assert.Equal("accepted",await admit.ExecuteScalarAsync());}
        await using var writer=new NpgsqlConnection(db.MigrationConnectionString);await writer.OpenAsync();await using var writing=await writer.BeginTransactionAsync();await Tenant(writer,writing);
        await using var insert=new NpgsqlCommand("INSERT INTO integration.direct_event_subscriptions(tenant_id,connection_id,schema_version,workflow_id,workflow_version) VALUES($1,$2,1,$3,1)",writer,writing);
        foreach(var x in new object[]{tenant,id,workflow})insert.Parameters.AddWithValue(x);var pending=insert.ExecuteNonQueryAsync();
        await using var observer=new NpgsqlConnection(db.MigrationConnectionString);await observer.OpenAsync();
        var deadline=DateTime.UtcNow.AddSeconds(10);var blocked=false;
        while(DateTime.UtcNow<deadline){await using var cmd=new NpgsqlCommand("SELECT wait_event_type='Lock' FROM pg_stat_activity WHERE pid=$1",observer);cmd.Parameters.AddWithValue(writer.ProcessID);blocked=(await cmd.ExecuteScalarAsync()) is true;if(blocked)break;Assert.False(pending.IsCompleted);await Task.Delay(20);}
        Assert.True(blocked,"Subscription writer did not wait on admission.");await admission.CommitAsync();Assert.Equal(1,await pending.WaitAsync(TimeSpan.FromSeconds(10)));await writing.CommitAsync();
        await using var verify=await observer.BeginTransactionAsync();await Tenant(observer,verify);
        await using var check=new NpgsqlCommand("SELECT i.delivery_status,i.subscription_revision,(SELECT count(*) FROM integration.direct_event_work w WHERE (w.tenant_id,w.inbox_id)=(i.tenant_id,i.id)),(SELECT revision FROM integration.direct_event_subscription_revision r WHERE (r.tenant_id,r.connection_id)=(i.tenant_id,i.connection_id)) FROM integration.direct_event_inbox i WHERE (i.tenant_id,i.id)=($1,$2)",observer,verify);
        check.Parameters.AddWithValue(tenant);check.Parameters.AddWithValue(inbox);
        await using var reader=await check.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal("no_subscription",reader.GetString(0));Assert.Equal(1L,reader.GetInt64(1));Assert.Equal(0L,reader.GetInt64(2));Assert.Equal(2L,reader.GetInt64(3));
    }


    [Theory]
    [InlineData("probe_direct_inbox(uuid,uuid,uuid,bigint,bytea,bytea,integer)",false)]
    [InlineData("probe_direct_inbox(uuid,uuid,uuid,bigint,bytea,bytea,integer)",true)]
    [InlineData("lock_direct_inbox_authority(uuid,uuid,uuid,bigint)",false)]
    [InlineData("lock_direct_inbox_authority(uuid,uuid,uuid,bigint)",true)]
    [InlineData("admit_direct_inbox(uuid,uuid,uuid,bigint,uuid,bytea,bytea,integer,text)",false)]
    [InlineData("admit_direct_inbox(uuid,uuid,uuid,bigint,uuid,bytea,bytea,integer,text)",true)]
    public async Task Role_validation_rejects_internal_function_execute(string signature,bool isPublic)
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();var role=isPublic?"PUBLIC":new NpgsqlCommandBuilder().QuoteIdentifier(db.ApplicationRole);
        await using var grant=new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION integration.{signature} TO {role}",c);await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DatabaseRoleGrants.ValidateAsync(c,db.ApplicationRole,default,requireContactSchema:true));
    }

    private async Task<Guid> NewConnection()
    {
        using var response=await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}",scope:"integrations.install");Assert.Equal(HttpStatusCode.Created,response.StatusCode);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());return json.RootElement.GetProperty("id").GetGuid();
    }
    private async Task Tenant(NpgsqlConnection c,NpgsqlTransaction tx)
    {await using var cmd=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx);cmd.Parameters.AddWithValue(tenant.ToString());await cmd.ExecuteNonQueryAsync();}
    private async Task<long> Revision(NpgsqlConnection c,NpgsqlTransaction tx,Guid id)
    {await using var cmd=new NpgsqlCommand("SELECT revision FROM integration.direct_event_subscription_revision WHERE tenant_id=$1 AND connection_id=$2",c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(id);var result=await cmd.ExecuteScalarAsync();return result is long value?value:0;}
    private async Task Catalog(NpgsqlConnection c,NpgsqlTransaction tx,Guid id)
    {await using var cmd=new NpgsqlCommand("INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema) VALUES($1,$2,1,'urn:test','test','/email','{}'::jsonb)",c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(id);await cmd.ExecuteNonQueryAsync();}
}

public sealed class HistoricalDirectInboxSubscriptionTests() : DefinitionEndpointFixture(durableCommits: true, initialMigration: "20261201071000_DirectInboxSnapshot")
{
    [Fact]
    public async Task Existing_connections_are_backfilled_with_empty_versioned_sets()
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        await using var ctx=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        var migrator=ctx.GetService<IMigrator>();
        var first=Guid.NewGuid();var second=Guid.NewGuid();
        foreach(var pair in new[]{(tenant,first),(other,second)})
        {
            await using var tx=await c.BeginTransactionAsync();await using(var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){set.Parameters.AddWithValue(pair.Item1.ToString());await set.ExecuteNonQueryAsync();}
            await using var insert=new NpgsqlCommand("INSERT INTO integration.direct_connections(tenant_id,id,name,base_url) VALUES($1,$2,'test','https://example.test')",c,tx);insert.Parameters.AddWithValue(pair.Item1);insert.Parameters.AddWithValue(pair.Item2);await insert.ExecuteNonQueryAsync();await tx.CommitAsync();
        }
        await migrator.MigrateAsync();
        foreach(var pair in new[]{(tenant,first),(other,second)})
        {
            await using var tx=await c.BeginTransactionAsync();await using(var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){set.Parameters.AddWithValue(pair.Item1.ToString());await set.ExecuteNonQueryAsync();}
            await using var query=new NpgsqlCommand("SELECT r.revision,(SELECT count(*) FROM integration.direct_event_subscriptions s WHERE (s.tenant_id,s.connection_id)=(r.tenant_id,r.connection_id)) FROM integration.direct_event_subscription_revision r WHERE (r.tenant_id,r.connection_id)=($1,$2)",c,tx);
            query.Parameters.AddWithValue(pair.Item1);query.Parameters.AddWithValue(pair.Item2);await using var reader=await query.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal(1L,reader.GetInt64(0));Assert.Equal(0L,reader.GetInt64(1));
        }
    }

}

public sealed class HistoricalSubscriptionRevisionRollbackTests
{
    [Fact]
    public async Task Rollback_preserves_existing_subscription_revision()
    {
        var db = new Integration.Fixtures.PostgresFixture(durableCommits: true);
        await db.InitializeAsync();
        try
        {
            await using var connection = new NpgsqlConnection(db.MigrationConnectionString);
            await connection.OpenAsync();
            await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
                .UseNpgsql(connection, p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
            var migrator = context.GetService<IMigrator>();
            await migrator.MigrateAsync("20261201072000_DirectSubscriptionRevisionFence");
            var tenant = Guid.NewGuid(); var id = Guid.NewGuid();
            await using (var tx = await connection.BeginTransactionAsync())
            {
                await using (var seed = new NpgsqlCommand("INSERT INTO platform.tenants VALUES($1,'A','active',now())", connection, tx))
                { seed.Parameters.AddWithValue(tenant); await seed.ExecuteNonQueryAsync(); }
                await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", connection, tx))
                { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
                await using (var insert = new NpgsqlCommand("INSERT INTO integration.direct_connections(tenant_id,id,name,base_url) VALUES($1,$2,'test','https://example.test')", connection, tx))
                { insert.Parameters.AddWithValue(tenant); insert.Parameters.AddWithValue(id); await insert.ExecuteNonQueryAsync(); }
                await tx.CommitAsync();
            }
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync("20261201071000_DirectInboxSnapshot"));
            Assert.Equal("P0001", blocked.SqlState);
            Assert.Equal("DIRECT_SUBSCRIPTION_REVISION_ROLLBACK_UNSAFE", blocked.MessageText);
            Assert.Contains("20261201072000_DirectSubscriptionRevisionFence", await context.Database.GetAppliedMigrationsAsync());
            await using var txVerify = await connection.BeginTransactionAsync();
            await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", connection, txVerify))
            { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
            await using var verify = new NpgsqlCommand("SELECT revision FROM integration.direct_event_subscription_revision WHERE tenant_id=$1 AND connection_id=$2", connection, txVerify);
            verify.Parameters.AddWithValue(tenant); verify.Parameters.AddWithValue(id);
            Assert.Equal(1L, await verify.ExecuteScalarAsync());
        }
        finally { await db.DisposeAsync(); }
    }
}
