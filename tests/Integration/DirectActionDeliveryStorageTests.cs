using Integration.Fixtures;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class DirectActionDeliveryStorageTests() : DefinitionEndpointFixture(durableCommits: true), IAsyncLifetime
{
    private readonly string workerLogin = "delivery_worker_" + Guid.NewGuid().ToString("N");
    async Task IAsyncLifetime.InitializeAsync()
    {
        await base.InitializeAsync();
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString)) { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, $"CREATE ROLE {PostgresFixture.Quote(workerLogin)} LOGIN NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(workerLogin)}"); }
        await using var owner = new NpgsqlConnection(db.AdminConnectionString); await owner.OpenAsync();
        await PostgresFixture.ExecuteAsync(owner, $"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(workerLogin)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(workerLogin)}");
    }
    private async Task UseWorker(NpgsqlConnection c, NpgsqlTransaction tx)
    {
        await using (var command=new NpgsqlCommand($"SET SESSION AUTHORIZATION {PostgresFixture.Quote(workerLogin)}",c,tx)) await command.ExecuteNonQueryAsync();
        await using var check=new NpgsqlCommand("SELECT session_user,has_table_privilege(session_user,(SELECT c.oid FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='integration' AND c.relname='direct_action_outbox'),'SELECT')",c,tx);
        await using var row=await check.ExecuteReaderAsync(); Assert.True(await row.ReadAsync()); Assert.Equal(workerLogin,row.GetString(0)); Assert.False(row.GetBoolean(1));
    }
    private static async Task UseOwner(NpgsqlConnection c, NpgsqlTransaction tx)
    { await using var command=new NpgsqlCommand("RESET SESSION AUTHORIZATION",c,tx); await command.ExecuteNonQueryAsync(); }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrashAfterMarkerAndBeforeSocketIsUnknownForUnverified(bool completesInTime)
    {
        await using var c=new NpgsqlConnection(db.AdminConnectionString); await c.OpenAsync();
        var connection=Guid.NewGuid(); var action=Guid.NewGuid();
        await using var tx=await c.BeginTransactionAsync();
        await using(var tenantCmd=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){tenantCmd.Parameters.AddWithValue(tenant.ToString());await tenantCmd.ExecuteNonQueryAsync();}
        await using(var auth=new NpgsqlCommand("INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2",c,tx)){auth.Parameters.AddWithValue(tenant);auth.Parameters.AddWithValue(workerLogin);await auth.ExecuteNonQueryAsync();}
        foreach(var sql in new[]{
            "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')",
            "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/receive','/email','{}','{}')",
            "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
        {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
        await using(var grant=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx)){grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(connection);grant.Parameters.AddWithValue(Guid.NewGuid());await grant.ExecuteNonQueryAsync();}
        await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",c,tx)) {foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
        await UseWorker(c,tx);
        Guid lease;
        await using(var claim=new NpgsqlCommand("SELECT lease_token FROM platform.claim_direct_action($1,'fixture',30)",c,tx)){claim.Parameters.AddWithValue(tenant);lease=(Guid)(await claim.ExecuteScalarAsync())!;}
        Guid permitId;
        await using(var permit=new NpgsqlCommand("SELECT status,permit_id FROM platform.permit_direct_action($1,$2,$3)",c,tx)){foreach(var v in new[]{tenant,action,lease})permit.Parameters.AddWithValue(v);await using var reader=await permit.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal("permitted",reader.GetString(0));permitId=reader.GetGuid(1);}
        if(completesInTime)
        {
            await using var finish=new NpgsqlCommand("SELECT platform.complete_direct_action($1,$2,$3,$4,$5,$6)",c,tx);
            foreach(var v in new object[]{tenant,action,lease,permitId,"succeeded",Guid.NewGuid()})finish.Parameters.AddWithValue(v);
            Assert.Equal("succeeded",await finish.ExecuteScalarAsync());await tx.CommitAsync();return;
        }
        await using(var deniedRetry=new NpgsqlCommand("SELECT platform.retry_direct_action($1,$2,$3,$4,0,$5)",c,tx))
        {foreach(var v in new object[]{tenant,action,lease,permitId,Guid.NewGuid()})deniedRetry.Parameters.AddWithValue(v);Assert.Equal("unsafe",await deniedRetry.ExecuteScalarAsync());}
        await UseOwner(c,tx);
        await using(var expire=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",c,tx)){expire.Parameters.AddWithValue(tenant);expire.Parameters.AddWithValue(action);await expire.ExecuteNonQueryAsync();}
        await UseWorker(c,tx);
        await using(var recover=new NpgsqlCommand("SELECT platform.recover_direct_action($1,$2)",c,tx)){recover.Parameters.AddWithValue(tenant);recover.Parameters.AddWithValue(action);Assert.Equal("outcome_unknown",await recover.ExecuteScalarAsync());}
        await using(var complete=new NpgsqlCommand("SELECT platform.complete_direct_action($1,$2,$3,$4,$5,$6)",c,tx))
        {foreach(var v in new object[]{tenant,action,lease,permitId,"succeeded",Guid.NewGuid()})complete.Parameters.AddWithValue(v); Assert.Equal("stale",await complete.ExecuteScalarAsync());}
        await using(var again=new NpgsqlCommand("SELECT count(*) FROM platform.claim_direct_action($1,'fixture',30)",c,tx)){again.Parameters.AddWithValue(tenant);Assert.Equal(0L,await again.ExecuteScalarAsync());}
        await tx.CommitAsync();
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdempotentRetryRetainsActionAndFencesStaleCompletion(bool windowExpired)
    {
        await using var c=new NpgsqlConnection(db.AdminConnectionString); await c.OpenAsync();
        var connection=Guid.NewGuid(); var action=Guid.NewGuid();
        await using var tx=await c.BeginTransactionAsync();
        await using(var tenantCmd=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){tenantCmd.Parameters.AddWithValue(tenant.ToString());await tenantCmd.ExecuteNonQueryAsync();}
        await using(var auth=new NpgsqlCommand("INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2",c,tx)){auth.Parameters.AddWithValue(tenant);auth.Parameters.AddWithValue(workerLogin);await auth.ExecuteNonQueryAsync();}
        foreach(var sql in new[]{
            "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')",
            "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,permanent_dedup_v1) VALUES($1,$2,1,'POST','/receive','/email','{}','{}',true)",
            "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
        {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
        await using(var grant=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx)){grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(connection);grant.Parameters.AddWithValue(Guid.NewGuid());await grant.ExecuteNonQueryAsync();}
        await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",c,tx)) {foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
        await UseWorker(c,tx);
        Guid lease;
        await using(var claim=new NpgsqlCommand("SELECT lease_token FROM platform.claim_direct_action($1,'fixture',30)",c,tx)){claim.Parameters.AddWithValue(tenant);lease=(Guid)(await claim.ExecuteScalarAsync())!;}
        Guid permitId;
        await using(var permit=new NpgsqlCommand("SELECT status,permit_id FROM platform.permit_direct_action_permanent_v1($1,$2,$3)",c,tx)){foreach(var v in new[]{tenant,action,lease})permit.Parameters.AddWithValue(v);await using var reader=await permit.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal("permitted",reader.GetString(0));permitId=reader.GetGuid(1);}
        await using(var schedule=new NpgsqlCommand("SELECT platform.retry_direct_action($1,$2,$3,$4,0,$5)",c,tx))
        {foreach(var v in new object[]{tenant,action,lease,permitId,Guid.NewGuid()})schedule.Parameters.AddWithValue(v);Assert.Equal("retry_wait",await schedule.ExecuteScalarAsync());}
        await using(var stale=new NpgsqlCommand("SELECT platform.complete_direct_action($1,$2,$3,$4,$5,$6)",c,tx))
        {foreach(var v in new object[]{tenant,action,lease,permitId,"succeeded",Guid.NewGuid()})stale.Parameters.AddWithValue(v);Assert.Equal("stale",await stale.ExecuteScalarAsync());}
        if(windowExpired) {await UseOwner(c,tx);await using var age=new NpgsqlCommand("UPDATE integration.direct_action_attempt SET created_at=clock_timestamp()-interval '25 hours' WHERE tenant_id=$1 AND action_id=$2",c,tx);age.Parameters.AddWithValue(tenant);age.Parameters.AddWithValue(action);await age.ExecuteNonQueryAsync();await UseWorker(c,tx);}
        Guid nextLease;
        await using(var claim=new NpgsqlCommand("SELECT action_id,lease_token FROM platform.claim_direct_action($1,'fixture',30)",c,tx))
        {claim.Parameters.AddWithValue(tenant);await using var reader=await claim.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal(action,reader.GetGuid(0));nextLease=reader.GetGuid(1);Assert.NotEqual(lease,nextLease);}
        if(windowExpired) {await using var denied=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action_permanent_v1($1,$2,$3)",c,tx);foreach(var v in new[]{tenant,action,nextLease})denied.Parameters.AddWithValue(v);Assert.Equal("expired",await denied.ExecuteScalarAsync());
          await UseOwner(c,tx);await using var check=new NpgsqlCommand("SELECT state FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2",c,tx);check.Parameters.AddWithValue(tenant);check.Parameters.AddWithValue(action);Assert.Equal("outcome_unknown",await check.ExecuteScalarAsync());}
        await tx.CommitAsync();
    }
    [Fact]
    public async Task IdempotentCrashAfterMarkerRecoversWithinWindow()
    {
        await using var c=new NpgsqlConnection(db.AdminConnectionString); await c.OpenAsync();
        var connection=Guid.NewGuid(); var action=Guid.NewGuid();
        await using var tx=await c.BeginTransactionAsync();
        await using(var tenantCmd=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){tenantCmd.Parameters.AddWithValue(tenant.ToString());await tenantCmd.ExecuteNonQueryAsync();}
        await using(var auth=new NpgsqlCommand("INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2",c,tx)){auth.Parameters.AddWithValue(tenant);auth.Parameters.AddWithValue(workerLogin);await auth.ExecuteNonQueryAsync();}
        foreach(var sql in new[]{
            "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')",
            "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,permanent_dedup_v1) VALUES($1,$2,1,'POST','/receive','/email','{}','{}',true)",
            "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
        {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
        await using(var grant=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx)){grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(connection);grant.Parameters.AddWithValue(Guid.NewGuid());await grant.ExecuteNonQueryAsync();}
        await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",c,tx)) {foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
        await UseWorker(c,tx);
        Guid lease;
        await using(var claim=new NpgsqlCommand("SELECT lease_token FROM platform.claim_direct_action($1,'fixture',30)",c,tx)){claim.Parameters.AddWithValue(tenant);lease=(Guid)(await claim.ExecuteScalarAsync())!;}
        Guid permitId;
        await using(var permit=new NpgsqlCommand("SELECT status,permit_id FROM platform.permit_direct_action_permanent_v1($1,$2,$3)",c,tx)){foreach(var v in new[]{tenant,action,lease})permit.Parameters.AddWithValue(v);await using var reader=await permit.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal("permitted",reader.GetString(0));permitId=reader.GetGuid(1);}
        await UseOwner(c,tx);
        await using(var expire=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",c,tx)){expire.Parameters.AddWithValue(tenant);expire.Parameters.AddWithValue(action);await expire.ExecuteNonQueryAsync();}
        await UseWorker(c,tx);
        await using(var recover=new NpgsqlCommand("SELECT platform.recover_direct_action($1,$2)",c,tx)){recover.Parameters.AddWithValue(tenant);recover.Parameters.AddWithValue(action);Assert.Equal("retry_wait",await recover.ExecuteScalarAsync());}
        await UseOwner(c,tx);
        await using(var due=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET retry_due=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",c,tx)){due.Parameters.AddWithValue(tenant);due.Parameters.AddWithValue(action);await due.ExecuteNonQueryAsync();}
        await UseWorker(c,tx);
        await using(var claim=new NpgsqlCommand("SELECT action_id FROM platform.claim_direct_action($1,'fixture',30)",c,tx)){claim.Parameters.AddWithValue(tenant);Assert.Equal(action,await claim.ExecuteScalarAsync());}
        await tx.CommitAsync();
    }
    [Fact]
    public async Task IdempotentCrashRemainsUnknownWithoutClockBound()
    {
        await using var c=new NpgsqlConnection(db.AdminConnectionString); await c.OpenAsync();
        var connection=Guid.NewGuid(); var action=Guid.NewGuid();
        await using var tx=await c.BeginTransactionAsync();
        await using(var tenantCmd=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){tenantCmd.Parameters.AddWithValue(tenant.ToString());await tenantCmd.ExecuteNonQueryAsync();}
        await using(var auth=new NpgsqlCommand("INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2",c,tx)){auth.Parameters.AddWithValue(tenant);auth.Parameters.AddWithValue(workerLogin);await auth.ExecuteNonQueryAsync();}
        foreach(var sql in new[]{
            "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')",
            "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,delivery_guarantee,dedup_retention_seconds) VALUES($1,$2,1,'POST','/receive','/email','{}','{}','receiver_idempotent',86400)",
            "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
        {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
        await using(var grant=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx)){grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(connection);grant.Parameters.AddWithValue(Guid.NewGuid());await grant.ExecuteNonQueryAsync();}
        await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",c,tx)) {foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
        await UseWorker(c,tx);
        Guid lease;
        await using(var claim=new NpgsqlCommand("SELECT lease_token FROM platform.claim_direct_action($1,'fixture',30)",c,tx)){claim.Parameters.AddWithValue(tenant);lease=(Guid)(await claim.ExecuteScalarAsync())!;}
        Guid permitId;
        await using(var permit=new NpgsqlCommand("SELECT status,permit_id FROM platform.permit_direct_action($1,$2,$3)",c,tx)){foreach(var v in new[]{tenant,action,lease})permit.Parameters.AddWithValue(v);await using var reader=await permit.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal("permitted",reader.GetString(0));permitId=reader.GetGuid(1);}
        await UseOwner(c,tx);
        await using(var expire=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",c,tx)){expire.Parameters.AddWithValue(tenant);expire.Parameters.AddWithValue(action);await expire.ExecuteNonQueryAsync();}
        await UseWorker(c,tx);
        await using(var recover=new NpgsqlCommand("SELECT platform.recover_direct_action($1,$2)",c,tx)){recover.Parameters.AddWithValue(tenant);recover.Parameters.AddWithValue(action);Assert.Equal("outcome_unknown",await recover.ExecuteScalarAsync());}
        await using(var claim=new NpgsqlCommand("SELECT count(*) FROM platform.claim_direct_action($1,'fixture',30)",c,tx)){claim.Parameters.AddWithValue(tenant);Assert.Equal(0L,await claim.ExecuteScalarAsync());}
        await tx.CommitAsync();
    }
    [Fact]
    public async Task UnboundedClockSkewNeverAuthorizesAutomaticRetry()
    {
        await using var c=new NpgsqlConnection(db.AdminConnectionString); await c.OpenAsync();
        var connection=Guid.NewGuid(); var action=Guid.NewGuid();
        await using var tx=await c.BeginTransactionAsync();
        await using(var tenantCmd=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){tenantCmd.Parameters.AddWithValue(tenant.ToString());await tenantCmd.ExecuteNonQueryAsync();}
        await using(var auth=new NpgsqlCommand("INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2",c,tx)){auth.Parameters.AddWithValue(tenant);auth.Parameters.AddWithValue(workerLogin);await auth.ExecuteNonQueryAsync();}
        foreach(var sql in new[]{
            "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')",
            "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,delivery_guarantee,dedup_retention_seconds) VALUES($1,$2,1,'POST','/receive','/email','{}','{}','receiver_idempotent',86400)",
            "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
        {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
        await using(var grant=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx)){grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(connection);grant.Parameters.AddWithValue(Guid.NewGuid());await grant.ExecuteNonQueryAsync();}
        await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",c,tx)) {foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
        await UseWorker(c,tx);
        Guid lease;
        await using(var claim=new NpgsqlCommand("SELECT lease_token FROM platform.claim_direct_action($1,'fixture',30)",c,tx)){claim.Parameters.AddWithValue(tenant);lease=(Guid)(await claim.ExecuteScalarAsync())!;}
        Guid permitId;
        await using(var permit=new NpgsqlCommand("SELECT status,permit_id FROM platform.permit_direct_action($1,$2,$3)",c,tx)){foreach(var v in new[]{tenant,action,lease})permit.Parameters.AddWithValue(v);await using var reader=await permit.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal("permitted",reader.GetString(0));permitId=reader.GetGuid(1);}
        // A worker five hours behind can believe an already-expired receiver window is valid.
        var databaseNow=DateTimeOffset.UtcNow;var firstPermit=databaseNow.AddHours(-25);var workerNow=databaseNow.AddHours(-5);
        Assert.NotNull(Platform.Infrastructure.Integrations.DirectActionOutcome.RetryDelay("receiver_idempotent",503,1,firstPermit,workerNow,86400,0,null));
        await using var retry=new NpgsqlCommand("SELECT platform.retry_direct_action($1,$2,$3,$4,0,$5)",c,tx);
        foreach(var v in new object[]{tenant,action,lease,permitId,Guid.NewGuid()})retry.Parameters.AddWithValue(v);
        Assert.Equal("unsafe",await retry.ExecuteScalarAsync());await tx.CommitAsync();
    }
    [Fact]
    public async Task ClaimRejectsPendingActionWithPreviousPermit()
    {
        await using var c=new NpgsqlConnection(db.AdminConnectionString); await c.OpenAsync();
        var connection=Guid.NewGuid(); var action=Guid.NewGuid();
        await using var tx=await c.BeginTransactionAsync();
        await using(var tenantCmd=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){tenantCmd.Parameters.AddWithValue(tenant.ToString());await tenantCmd.ExecuteNonQueryAsync();}
        await using(var auth=new NpgsqlCommand("INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2",c,tx)){auth.Parameters.AddWithValue(tenant);auth.Parameters.AddWithValue(workerLogin);await auth.ExecuteNonQueryAsync();}
        foreach(var sql in new[]{
            "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')",
            "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,delivery_guarantee,dedup_retention_seconds) VALUES($1,$2,1,'POST','/receive','/email','{}','{}','receiver_idempotent',86400)",
            "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
        {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
        await using(var grant=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx)){grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(connection);grant.Parameters.AddWithValue(Guid.NewGuid());await grant.ExecuteNonQueryAsync();}
        await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",c,tx)) {foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
        await UseWorker(c,tx);
        Guid lease;
        await using(var claim=new NpgsqlCommand("SELECT lease_token FROM platform.claim_direct_action($1,'fixture',30)",c,tx)){claim.Parameters.AddWithValue(tenant);lease=(Guid)(await claim.ExecuteScalarAsync())!;}
        Guid permitId;
        await using(var permit=new NpgsqlCommand("SELECT status,permit_id FROM platform.permit_direct_action($1,$2,$3)",c,tx)){foreach(var v in new[]{tenant,action,lease})permit.Parameters.AddWithValue(v);await using var reader=await permit.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal("permitted",reader.GetString(0));permitId=reader.GetGuid(1);}
        // A pre-upgrade automatic retry can be leased with an earlier attempt already recorded.
        await UseOwner(c,tx);
        await using(var legacyLease=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET state='leased' WHERE tenant_id=$1 AND id=$2",c,tx)){legacyLease.Parameters.AddWithValue(tenant);legacyLease.Parameters.AddWithValue(action);await legacyLease.ExecuteNonQueryAsync();}
        await UseWorker(c,tx);
        await using(var release=new NpgsqlCommand("SELECT platform.finish_direct_action_before_permit($1,$2,$3,'pending',$4)",c,tx))
        {foreach(var v in new[]{tenant,action,lease,Guid.NewGuid()})release.Parameters.AddWithValue(v);Assert.Equal(false,await release.ExecuteScalarAsync());}
        await UseOwner(c,tx);
        await using(var checkUnknown=new NpgsqlCommand("SELECT state FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2",c,tx)){checkUnknown.Parameters.AddWithValue(tenant);checkUnknown.Parameters.AddWithValue(action);Assert.Equal("outcome_unknown",await checkUnknown.ExecuteScalarAsync());}
        await UseWorker(c,tx);
        // Simulate a legacy confirmed-not-applied/pending row, and ensure claim will not resend it.
        await UseOwner(c,tx);
        await using(var legacy=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET state='pending',lease_token=NULL,lease_until=NULL,lease_worker=NULL WHERE tenant_id=$1 AND id=$2",c,tx)){legacy.Parameters.AddWithValue(tenant);legacy.Parameters.AddWithValue(action);await legacy.ExecuteNonQueryAsync();}
        await UseWorker(c,tx);
        await using(var claimAgain=new NpgsqlCommand("SELECT count(*) FROM platform.claim_direct_action($1,'fixture',30)",c,tx)){claimAgain.Parameters.AddWithValue(tenant);Assert.Equal(0L,await claimAgain.ExecuteScalarAsync());}
        await UseOwner(c,tx);
        await using(var legacyPermit=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET state='leased',lease_token=$3,lease_until=clock_timestamp()+interval '30 seconds' WHERE tenant_id=$1 AND id=$2",c,tx)){legacyPermit.Parameters.AddWithValue(tenant);legacyPermit.Parameters.AddWithValue(action);legacyPermit.Parameters.AddWithValue(lease);await legacyPermit.ExecuteNonQueryAsync();}
        await UseWorker(c,tx);
        await using(var secondPermit=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action($1,$2,$3)",c,tx)){foreach(var v in new[]{tenant,action,lease})secondPermit.Parameters.AddWithValue(v);Assert.Equal("fencing_required",await secondPermit.ExecuteScalarAsync());}
        await tx.CommitAsync();
    }
}
