using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectActionClockFenceMigrationTests
{
    [Fact]
    public async Task UpgradeFencesQueuedAndLeasedAutomaticRetries()
    {
        var db=new PostgresFixture(durableCommits:true);await db.InitializeAsync();
        try
        {
            await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
            await using var context=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
            var migrator=context.GetService<IMigrator>();await migrator.MigrateAsync("20261201088000_DirectActionRetry");
            var tenant=Guid.NewGuid();var connection=Guid.NewGuid();var first=Guid.NewGuid();var second=Guid.NewGuid();var third=Guid.NewGuid();var fresh=Guid.NewGuid();
            await using(var tx=await c.BeginTransactionAsync())
            {
                await using(var insert=new NpgsqlCommand("INSERT INTO platform.tenants VALUES($1,'A','active',now())",c,tx)){insert.Parameters.AddWithValue(tenant);await insert.ExecuteNonQueryAsync();}
                await using(var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){setting.Parameters.AddWithValue(tenant.ToString());await setting.ExecuteNonQueryAsync();}
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,delivery_guarantee,dedup_retention_seconds) VALUES($1,$2,1,'POST','/receive','/email','{}','{}','receiver_idempotent',86400)", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
                await using(var auth=new NpgsqlCommand("INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2",c,tx)){auth.Parameters.AddWithValue(tenant);auth.Parameters.AddWithValue(db.MigrationRole);await auth.ExecuteNonQueryAsync();}
                await using(var grant=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx)){grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(connection);grant.Parameters.AddWithValue(Guid.NewGuid());await grant.ExecuteNonQueryAsync();}
                foreach(var action in new[]{first,second,third})
                {
                    await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",c,tx)){foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
                    Guid lease;await using(var claim=new NpgsqlCommand("SELECT lease_token FROM platform.claim_direct_action($1,'fixture',30)",c,tx)){claim.Parameters.AddWithValue(tenant);lease=(Guid)(await claim.ExecuteScalarAsync())!;}
                    Guid permit;await using(var command=new NpgsqlCommand("SELECT status,permit_id FROM platform.permit_direct_action($1,$2,$3)",c,tx)){foreach(var v in new[]{tenant,action,lease})command.Parameters.AddWithValue(v);await using var reader=await command.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal("permitted",reader.GetString(0));permit=reader.GetGuid(1);}
                    await using(var retry=new NpgsqlCommand("SELECT platform.retry_direct_action($1,$2,$3,$4,0,$5)",c,tx)){foreach(var v in new object[]{tenant,action,lease,permit,Guid.NewGuid()})retry.Parameters.AddWithValue(v);Assert.Equal("retry_wait",await retry.ExecuteScalarAsync());}
                    if(action==first || action==third) {
                        Guid reLease;await using(var reclaim=new NpgsqlCommand("SELECT action_id,lease_token FROM platform.claim_direct_action($1,'fixture',30)",c,tx)){reclaim.Parameters.AddWithValue(tenant);await using var reader=await reclaim.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal(action,reader.GetGuid(0));reLease=reader.GetGuid(1);}
                        if(action==third) {await using var release=new NpgsqlCommand("SELECT platform.finish_direct_action_before_permit($1,$2,$3,'pending',$4)",c,tx);foreach(var value in new[]{tenant,action,reLease,Guid.NewGuid()})release.Parameters.AddWithValue(value);Assert.Equal(true,await release.ExecuteScalarAsync());}
                    }
                    if(action==second) {await using var future=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET retry_due=clock_timestamp()+interval '1 hour' WHERE tenant_id=$1 AND id=$2",c,tx);future.Parameters.AddWithValue(tenant);future.Parameters.AddWithValue(action);await future.ExecuteNonQueryAsync();}
                }
                await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",c,tx)){foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),fresh,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
                await tx.CommitAsync();
            }
            await migrator.MigrateAsync();
            await using var checkTx=await c.BeginTransactionAsync();await using(var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,checkTx)){setting.Parameters.AddWithValue(tenant.ToString());await setting.ExecuteNonQueryAsync();}
            await using var query=new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox WHERE tenant_id=$1 AND state='outcome_unknown' AND lease_token IS NULL",c,checkTx);query.Parameters.AddWithValue(tenant);Assert.Equal(3L,await query.ExecuteScalarAsync());
            await using var freshQuery=new NpgsqlCommand("SELECT state FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2",c,checkTx);freshQuery.Parameters.AddWithValue(tenant);freshQuery.Parameters.AddWithValue(fresh);Assert.Equal("pending",await freshQuery.ExecuteScalarAsync());await checkTx.CommitAsync();
        }
        finally {await db.DisposeAsync();}
    }
}
