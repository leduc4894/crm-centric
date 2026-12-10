using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.Infrastructure.Persistence;
using Integration.Fixtures;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Integration;

public sealed class DirectActionSecurityStorageTests() : DefinitionEndpointFixture(durableCommits: true), IAsyncLifetime
{
    private readonly string workerLogin = "action_security_" + Guid.NewGuid().ToString("N");
    private readonly string workerPassword = Guid.NewGuid().ToString("N");
    private string WorkerConnectionString => new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = workerLogin, Password = workerPassword }.ConnectionString;
    async Task IAsyncLifetime.InitializeAsync()
    {
        await base.InitializeAsync();
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        {
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin, $"CREATE ROLE {PostgresFixture.Quote(workerLogin)} LOGIN PASSWORD '{workerPassword}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(workerLogin)}");
        }
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        await PostgresFixture.ExecuteAsync(owner, $"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(workerLogin)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(workerLogin)}");
    }

    private async Task<(Guid connection, Guid action)> Seed(bool grant=true, bool enqueue=true, bool permanent=false)
    {
        var connection=Guid.NewGuid(); var action=Guid.NewGuid();
        await using var c=new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using var tx=await c.BeginTransactionAsync(); await Tenant(c,tx,tenant);
        var statements = new [] {
            "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'synthetic','https://example.test','active')",
            "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/receive','/email','{}','{}')",
            "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"
        };
        if(permanent) statements[1]=statements[1].Replace("input_schema,output_schema) VALUES($1,$2,1,'POST','/receive','/email','{}','{}')", "input_schema,output_schema,permanent_dedup_v1) VALUES($1,$2,1,'POST','/receive','/email','{}','{}',true)");
        foreach(var sql in statements) { await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(Guid.NewGuid());await cmd.ExecuteNonQueryAsync(); }
        await Authorize(c,tx,tenant,workerLogin);
        if(grant) await Grant(c,tx,tenant,connection,true);
        if(enqueue) await using(var cmd=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",c,tx))
        {foreach(var value in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})cmd.Parameters.AddWithValue(value); Assert.Equal("created",await cmd.ExecuteScalarAsync());}
        await tx.CommitAsync();return(connection,action);
    }
    private static async Task Authorize(NpgsqlConnection c,NpgsqlTransaction tx,Guid t,string login)
    {
        await using var cmd=new NpgsqlCommand("INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name) SELECT $1,r.oid,r.rolname FROM pg_roles r WHERE r.rolname=$2 ON CONFLICT DO NOTHING",c,tx);
        cmd.Parameters.AddWithValue(t);cmd.Parameters.AddWithValue(login);await cmd.ExecuteNonQueryAsync();
    }
    private static async Task Grant(NpgsqlConnection c,NpgsqlTransaction tx,Guid t,Guid connection,bool active)
    {
        await using var cmd=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,$3,$4)",c,tx);
        cmd.Parameters.AddWithValue(t);cmd.Parameters.AddWithValue(connection);cmd.Parameters.AddWithValue(active);cmd.Parameters.AddWithValue(Guid.NewGuid());await cmd.ExecuteNonQueryAsync();
    }
    private static async Task Tenant(NpgsqlConnection c,NpgsqlTransaction tx,Guid id)
    {await using var cmd=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx);cmd.Parameters.AddWithValue(id.ToString());await cmd.ExecuteNonQueryAsync();}
    private async Task<Guid> Claim(Guid id)
    {
        await using var c=new NpgsqlConnection(WorkerConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
        await using var cmd=new NpgsqlCommand("SELECT lease_token FROM platform.claim_direct_action($1,'fixture',30)",c,tx);cmd.Parameters.AddWithValue(tenant);
        var result=await cmd.ExecuteScalarAsync();Assert.IsType<Guid>(result);await tx.CommitAsync();return (Guid)result!;
    }
    private async Task<string> Permit(Guid action, Guid lease, Guid tenantId)
    {
        await using var c=new NpgsqlConnection(WorkerConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenantId);
        await using var cmd=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action($1,$2,$3)",c,tx);foreach(var value in new[]{tenantId,action,lease})cmd.Parameters.AddWithValue(value);
        var status=(string)(await cmd.ExecuteScalarAsync())!;await tx.CommitAsync();return status;
    }
    [Fact]
    public async Task ScopeRevokeAndRegrantCannotReviveOldLeaseOrCancelCommittedPermit()
    {
        var (_, action) = await Seed();
        var (_, inFlight) = await Seed();
        var worker = "scope_worker_" + Guid.NewGuid().ToString("N"); var actor = "scope_actor_" + Guid.NewGuid().ToString("N"); var password = Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, $"CREATE ROLE {PostgresFixture.Quote(worker)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; CREATE ROLE {PostgresFixture.Quote(actor)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(worker)}, {PostgresFixture.Quote(actor)}"); }
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();
            await PostgresFixture.ExecuteAsync(owner, $"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(worker)}, {PostgresFixture.Quote(actor)}; GRANT EXECUTE ON FUNCTION platform.set_direct_action_worker_scope(uuid,text,boolean,uuid) TO {PostgresFixture.Quote(actor)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(worker)}");
            await using var tx=await owner.BeginTransactionAsync(); await Tenant(owner,tx,tenant);
            await using var seed=new NpgsqlCommand("INSERT INTO integration.direct_action_scope_operator(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2",owner,tx);seed.Parameters.AddWithValue(tenant);seed.Parameters.AddWithValue(actor);await seed.ExecuteNonQueryAsync();await tx.CommitAsync();
        }
        var opString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = actor, Password = password }.ConnectionString;
        var workerString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = worker, Password = password }.ConnectionString;
        async Task Scope(bool enabled)
        {
            await using var c=new NpgsqlConnection(opString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
            await using var cmd=new NpgsqlCommand("SELECT platform.set_direct_action_worker_scope($1,$2,$3,$4)",c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(worker);cmd.Parameters.AddWithValue(enabled);cmd.Parameters.AddWithValue(Guid.NewGuid());await cmd.ExecuteNonQueryAsync();await tx.CommitAsync();
        }
        async Task<Guid> WorkerClaim()
        {
            await using var c=new NpgsqlConnection(workerString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
            await using var cmd=new NpgsqlCommand("SELECT action_id,lease_token FROM platform.claim_direct_action($1,'scope-test',60)",c,tx);cmd.Parameters.AddWithValue(tenant);
            await using var reader=await cmd.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());var id=reader.GetGuid(0);var token=reader.GetGuid(1);await reader.DisposeAsync();await tx.CommitAsync();return token;
        }
        async Task<string> WorkerPermit(Guid id,Guid lease)
        {
            await using var c=new NpgsqlConnection(workerString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
            await using var cmd=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action($1,$2,$3)",c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(id);cmd.Parameters.AddWithValue(lease);var result=(string)(await cmd.ExecuteScalarAsync())!;await tx.CommitAsync();return result;
        }
        await Scope(true);
        // Seed order determines which action the SQL claim chooses; use the leased id, not an assumed order.
        await using var firstConnection=new NpgsqlConnection(workerString);await firstConnection.OpenAsync();Guid firstId,firstLease;
        await using (var tx=await firstConnection.BeginTransactionAsync())
        { await Tenant(firstConnection,tx,tenant);await using var cmd=new NpgsqlCommand("SELECT action_id,lease_token FROM platform.claim_direct_action($1,'scope-test',60)",firstConnection,tx);cmd.Parameters.AddWithValue(tenant);await using var row=await cmd.ExecuteReaderAsync();Assert.True(await row.ReadAsync());firstId=row.GetGuid(0);firstLease=row.GetGuid(1);await row.DisposeAsync();await tx.CommitAsync(); }
        Assert.Equal("permitted",await WorkerPermit(firstId,firstLease));
        var remaining = firstId == action ? inFlight : action; var oldLease = await WorkerClaim();
        await Scope(false); await Scope(true);
        Assert.Equal("unavailable",await WorkerPermit(remaining,oldLease));
        var newLease=await WorkerClaim();Assert.NotEqual(oldLease,newLease);Assert.Equal("permitted",await WorkerPermit(remaining,newLease));
        await using var verify=new NpgsqlConnection(db.MigrationConnectionString);await verify.OpenAsync();await using var verifyTx=await verify.BeginTransactionAsync();await Tenant(verify,verifyTx,tenant);
        await using var query=new NpgsqlCommand("SELECT state FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2",verify,verifyTx);query.Parameters.AddWithValue(tenant);query.Parameters.AddWithValue(firstId);Assert.Equal("sending",await query.ExecuteScalarAsync());
    }

    [Fact] public async Task PermanentCatalogCanEnqueueWithoutFixtureOverride()
    {
        var (_,action)=await Seed(permanent:true);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
        await using var cmd=new NpgsqlCommand("SELECT permanent_dedup_v1 FROM integration.direct_action_outbox WHERE (tenant_id,id)=($1,$2)",c,tx);
        cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(action);Assert.Equal(true,await cmd.ExecuteScalarAsync());
    }
    [Fact] public async Task OldWorkerCannotPermitPermanentAction()
    {
        var (_, action)=await Seed(permanent:true); var lease=await Claim(action);
        Assert.Equal("capability_required",await Permit(action,lease,tenant));
        Assert.Equal(0,await Count("integration.direct_action_attempt",tenant));
        await using var c=new NpgsqlConnection(WorkerConnectionString); await c.OpenAsync(); await using var tx=await c.BeginTransactionAsync(); await Tenant(c,tx,tenant);
        await using var cmd=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action_permanent_v1($1,$2,$3)",c,tx);
        foreach(var value in new[]{tenant,action,lease}) cmd.Parameters.AddWithValue(value);
        Assert.Equal("permitted",await cmd.ExecuteScalarAsync()); await tx.CommitAsync();
        Assert.Equal(1,await Count("integration.direct_action_attempt",tenant));
    }
    [Fact] public async Task PermanentPermitCannotUpgradeFiniteActionOrCrossTenant()
    {
        var (_,action)=await Seed();var lease=await Claim(action);
        await using var c=new NpgsqlConnection(WorkerConnectionString);await c.OpenAsync();
        await using(var tx=await c.BeginTransactionAsync())
        {
            await Tenant(c,tx,tenant);await using var cmd=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action_permanent_v1($1,$2,$3)",c,tx);
            foreach(var value in new[]{tenant,action,lease})cmd.Parameters.AddWithValue(value);
            Assert.Equal("capability_required",await cmd.ExecuteScalarAsync());await tx.CommitAsync();
        }
        await using(var tx=await c.BeginTransactionAsync())
        {
            await Tenant(c,tx,other);await using var cmd=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action_permanent_v1($1,$2,$3)",c,tx);
            foreach(var value in new[]{other,action,lease})cmd.Parameters.AddWithValue(value);
            var error=await Assert.ThrowsAsync<PostgresException>(()=>cmd.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);
        }
        Assert.Equal(0,await Count("integration.direct_action_attempt",tenant));
    }
    [Fact] public async Task PermanentPermitFailsClosedIfPinnedCatalogCapabilityDiffers()
    {
        var (connection,action)=await Seed(permanent:true);var lease=await Claim(action);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
        // Simulate a damaged or incorrectly restored catalog; never mutate an attestation in production.
        foreach(var sql in new[]{"ALTER TABLE integration.direct_action_catalog DISABLE TRIGGER guard_permanent_dedup_catalog", "UPDATE integration.direct_action_catalog SET permanent_dedup_v1=false WHERE tenant_id=$1 AND connection_id=$2 AND schema_version=1", "ALTER TABLE integration.direct_action_catalog ENABLE TRIGGER guard_permanent_dedup_catalog"})
        {await using var cmd=new NpgsqlCommand(sql,c,tx);if(sql.Contains("$1")){cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);}await cmd.ExecuteNonQueryAsync();}
        await tx.CommitAsync();
        await using var worker=new NpgsqlConnection(WorkerConnectionString);await worker.OpenAsync();await using var workerTx=await worker.BeginTransactionAsync();await Tenant(worker,workerTx,tenant);
        await using var permit=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action_permanent_v1($1,$2,$3)",worker,workerTx);
        foreach(var value in new[]{tenant,action,lease})permit.Parameters.AddWithValue(value);
        Assert.Equal("inactive",await permit.ExecuteScalarAsync());
    }
    [Fact] public async Task AttemptContextUsesDurableHistoryNotWorkerClaim()
    {
        var (_,action)=await Seed(permanent:true);var lease=await Claim(action);
        await using var c=new NpgsqlConnection(WorkerConnectionString);await c.OpenAsync();
        await using(var tx=await c.BeginTransactionAsync())
        {
            await Tenant(c,tx,tenant);
            await using(var context=new NpgsqlCommand("SELECT permanent_dedup_v1,prior_potentially_sent FROM platform.read_direct_action_attempt_context($1,$2,$3)",c,tx))
            { foreach(var value in new[]{tenant,action,lease})context.Parameters.AddWithValue(value);await using var reader=await context.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.True(reader.GetBoolean(0));Assert.False(reader.GetBoolean(1)); }
            await using(var permit=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action_permanent_v1($1,$2,$3)",c,tx))
            { foreach(var value in new[]{tenant,action,lease})permit.Parameters.AddWithValue(value);Assert.Equal("permitted",await permit.ExecuteScalarAsync()); }
            await tx.CommitAsync();
        }
        var successor=Guid.NewGuid();
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        { await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);
            await using var change=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET state='leased',lease_token=$3,lease_until=clock_timestamp()+interval '60 seconds' WHERE (tenant_id,id)=($1,$2)",owner,tx);
            change.Parameters.AddWithValue(tenant);change.Parameters.AddWithValue(action);change.Parameters.AddWithValue(successor);await change.ExecuteNonQueryAsync();await tx.CommitAsync();}
        await using(var tx=await c.BeginTransactionAsync())
        {
            await Tenant(c,tx,tenant);
            await using var context=new NpgsqlCommand("SELECT permanent_dedup_v1,prior_potentially_sent FROM platform.read_direct_action_attempt_context($1,$2,$3)",c,tx);
            foreach(var value in new[]{tenant,action,successor})context.Parameters.AddWithValue(value);await using var reader=await context.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());Assert.True(reader.GetBoolean(0));Assert.True(reader.GetBoolean(1));
        }
    }
    [Fact] public async Task PermanentActionMayScheduleBoundedRetryWithSameIdentity()
    {
        var (_,action)=await Seed(permanent:true);var lease=await Claim(action);Guid permit;
        await using(var c=new NpgsqlConnection(WorkerConnectionString))
        {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
            await using var cmd=new NpgsqlCommand("SELECT status,permit_id FROM platform.permit_direct_action_permanent_v1($1,$2,$3)",c,tx);
            foreach(var value in new[]{tenant,action,lease})cmd.Parameters.AddWithValue(value);await using var reader=await cmd.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal("permitted",reader.GetString(0));permit=reader.GetGuid(1);await reader.DisposeAsync();await tx.CommitAsync();}
        await using(var c=new NpgsqlConnection(WorkerConnectionString))
        {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
            await using var cmd=new NpgsqlCommand("SELECT platform.retry_direct_action($1,$2,$3,$4,0,$5)",c,tx);
            foreach(var value in new[]{tenant,action,lease,permit,Guid.NewGuid()})cmd.Parameters.AddWithValue(value);
            Assert.Equal("retry_wait",await cmd.ExecuteScalarAsync());await tx.CommitAsync();}
        var second=await Claim(action); Assert.NotEqual(lease,second);
        await using(var c=new NpgsqlConnection(WorkerConnectionString))
        {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
            await using var cmd=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action_permanent_v1($1,$2,$3)",c,tx);
            foreach(var value in new[]{tenant,action,second})cmd.Parameters.AddWithValue(value);
            Assert.Equal("permitted",await cmd.ExecuteScalarAsync());await tx.CommitAsync();}
        Assert.Equal(2,await Count("integration.direct_action_attempt",tenant));
    }
    [Fact] public async Task PermanentCrashAfterMarkerCanRecoverWithSameAction()
    {
        var (_,action)=await Seed(permanent:true);var first=await Claim(action);Guid permit;
        await using(var worker=new NpgsqlConnection(WorkerConnectionString))
        {await worker.OpenAsync();await using var tx=await worker.BeginTransactionAsync();await Tenant(worker,tx,tenant);
            await using var cmd=new NpgsqlCommand("SELECT status,permit_id FROM platform.permit_direct_action_permanent_v1($1,$2,$3)",worker,tx);
            foreach(var value in new[]{tenant,action,first})cmd.Parameters.AddWithValue(value);await using var reader=await cmd.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal("permitted",reader.GetString(0));permit=reader.GetGuid(1);await reader.DisposeAsync();await tx.CommitAsync();}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);
            await using var expire=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE (tenant_id,id)=($1,$2)",owner,tx);expire.Parameters.AddWithValue(tenant);expire.Parameters.AddWithValue(action);await expire.ExecuteNonQueryAsync();await tx.CommitAsync();}
        await using(var worker=new NpgsqlConnection(WorkerConnectionString))
        {await worker.OpenAsync();await using var tx=await worker.BeginTransactionAsync();await Tenant(worker,tx,tenant);
            await using var recover=new NpgsqlCommand("SELECT platform.recover_direct_action($1,$2)",worker,tx);recover.Parameters.AddWithValue(tenant);recover.Parameters.AddWithValue(action);Assert.Equal("retry_wait",await recover.ExecuteScalarAsync());await tx.CommitAsync();}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);
            await using var due=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET retry_due=clock_timestamp()-interval '1 second' WHERE (tenant_id,id)=($1,$2)",owner,tx);due.Parameters.AddWithValue(tenant);due.Parameters.AddWithValue(action);await due.ExecuteNonQueryAsync();await tx.CommitAsync();}
        var second=await Claim(action);Assert.NotEqual(first,second);
        await using(var worker=new NpgsqlConnection(WorkerConnectionString))
        {await worker.OpenAsync();await using var tx=await worker.BeginTransactionAsync();await Tenant(worker,tx,tenant);
            await using(var stale=new NpgsqlCommand("SELECT platform.complete_direct_action($1,$2,$3,$4,'succeeded',$5)",worker,tx))
            {foreach(var value in new[]{tenant,action,first,permit,Guid.NewGuid()})stale.Parameters.AddWithValue(value);Assert.Equal("stale",await stale.ExecuteScalarAsync());}
            await using(var next=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action_permanent_v1($1,$2,$3)",worker,tx))
            {foreach(var value in new[]{tenant,action,second})next.Parameters.AddWithValue(value);Assert.Equal("permitted",await next.ExecuteScalarAsync());}await tx.CommitAsync();}
        Assert.Equal(2,await Count("integration.direct_action_attempt",tenant));
    }
    [Fact] public async Task WorkerRecoversExpiredSendingWithoutIssuingAnotherPermit()
    {
        var (_,action)=await Seed();var lease=await Claim(action);Assert.Equal("permitted",await Permit(action,lease,tenant));
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);
            await using var expire=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",owner,tx);expire.Parameters.AddWithValue(tenant);expire.Parameters.AddWithValue(action);await expire.ExecuteNonQueryAsync();await tx.CommitAsync();}
        await using(var worker=new NpgsqlConnection(WorkerConnectionString))
        {await worker.OpenAsync();await using var tx=await worker.BeginTransactionAsync();await Tenant(worker,tx,tenant);
            await using(var recover=new NpgsqlCommand("SELECT platform.recover_direct_action_batch($1,10)",worker,tx)){recover.Parameters.AddWithValue(tenant);Assert.Equal(1,await recover.ExecuteScalarAsync());}
            await using(var claim=new NpgsqlCommand("SELECT count(*) FROM platform.claim_direct_action($1,'fixture',30)",worker,tx)){claim.Parameters.AddWithValue(tenant);Assert.Equal(0L,await claim.ExecuteScalarAsync());}await tx.CommitAsync();}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);await using var state=new NpgsqlCommand("SELECT state FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2",owner,tx);state.Parameters.AddWithValue(tenant);state.Parameters.AddWithValue(action);Assert.Equal("outcome_unknown",await state.ExecuteScalarAsync());}
    }
    [Fact] public async Task DisableBeforePermitPreventsSend()
    {
        var (connection,action)=await Seed();var lease=await Claim(action);
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString)) {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);await using var cmd=new NpgsqlCommand("UPDATE integration.direct_connections SET state='disabled',version=version+1 WHERE tenant_id=$1 AND id=$2",c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();await tx.CommitAsync();}
        Assert.Equal("inactive",await Permit(action,lease,tenant));
        Assert.Equal(0,await Count("integration.direct_action_attempt",tenant));
    }
    [Fact] public async Task PermitBeforeDisableIsInFlightAndCannotDuplicate()
    {
        var (connection,action)=await Seed();var lease=await Claim(action);
        Assert.Equal("permitted",await Permit(action,lease,tenant));
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString)) {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);await using var cmd=new NpgsqlCommand("UPDATE integration.direct_connections SET state='disabled',version=version+1 WHERE tenant_id=$1 AND id=$2",c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();await tx.CommitAsync();}
        Assert.NotEqual("permitted",await Permit(action,lease,tenant));
        Assert.Equal(1,await Count("integration.direct_action_attempt",tenant));
    }
    [Theory]
    [InlineData("credential")]
    [InlineData("catalog")]
    [InlineData("version")]
    public async Task RevokeRotateOrCatalogChangeFencesStaleClaim(string change)
    {
        var (connection,action)=await Seed();var lease=await Claim(action);
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
            if (change=="credential")
            {
                await using var op=new NpgsqlCommand("INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) SELECT tenant_id,connection_id,reference_id,gen_random_uuid(),'fixture','fixture',slot,decode(repeat('00',32),'hex'),1,'published' FROM integration.direct_credential_bindings WHERE (tenant_id,connection_id,slot)=($1,$2,'outbound-api-key')",c,tx);
                op.Parameters.AddWithValue(tenant);op.Parameters.AddWithValue(connection);await op.ExecuteNonQueryAsync();
            }
            var sql=change switch {
                "credential" => "UPDATE integration.direct_credential_bindings SET status='revoked' WHERE tenant_id=$1 AND connection_id=$2 AND slot='outbound-api-key'",
                "catalog" => "UPDATE integration.direct_action_catalog SET active=false WHERE tenant_id=$1 AND connection_id=$2",
                _ => "UPDATE integration.direct_connections SET version=version+1 WHERE tenant_id=$1 AND id=$2" };
            await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();await tx.CommitAsync();
        }
        Assert.Equal("inactive",await Permit(action,lease,tenant));Assert.Equal(0,await Count("integration.direct_action_attempt",tenant));
    }
    [Fact] public async Task LeaseExpiryCannotDuplicatePermit()
    {
        var (_,action)=await Seed();var first=await Claim(action);
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
        {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);await using var cmd=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(action);await cmd.ExecuteNonQueryAsync();await tx.CommitAsync();}
        var second=await Claim(action);Assert.NotEqual(first,second);Assert.NotEqual("permitted",await Permit(action,first,tenant));
        Assert.Equal("permitted",await Permit(action,second,tenant));Assert.NotEqual("permitted",await Permit(action,second,tenant));
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
        {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);await using(var expire=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",c,tx)){expire.Parameters.AddWithValue(tenant);expire.Parameters.AddWithValue(action);await expire.ExecuteNonQueryAsync();}await tx.CommitAsync();}
        await using(var c=new NpgsqlConnection(WorkerConnectionString))
        {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);await using var claim=new NpgsqlCommand("SELECT count(*) FROM platform.claim_direct_action($1,'fixture',30)",c,tx);claim.Parameters.AddWithValue(tenant);Assert.Equal(0L,await claim.ExecuteScalarAsync());await tx.CommitAsync();}
        Assert.Equal(1,await Count("integration.direct_action_attempt",tenant));
    }
    [Fact] public async Task WrongTenantCannotPermit()
    {
        var (_,action)=await Seed();var lease=await Claim(action);
        var denied=await Assert.ThrowsAsync<PostgresException>(()=>Permit(action,lease,other));Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);Assert.Equal(0,await Count("integration.direct_action_attempt",tenant));
    }
    [Fact] public async Task ApplicationRoleCannotExecuteClaimOrPermit()
    {
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString);await app.OpenAsync();
        await using var tx=await app.BeginTransactionAsync();await Tenant(app,tx,tenant);
        await using var cmd=new NpgsqlCommand("SELECT * FROM platform.claim_direct_action($1,'fixture',30)",app,tx);cmd.Parameters.AddWithValue(tenant);
        var error=await Assert.ThrowsAsync<PostgresException>(()=>cmd.ExecuteNonQueryAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);
    }

    [Fact] public async Task DisableCommitWinsWhenPermitWaitsOnLifecycleLock()
    {
        var (connection,action)=await Seed();var lease=await Claim(action);
        await using var holder=new NpgsqlConnection(db.MigrationConnectionString);await holder.OpenAsync();
        await using var tx=await holder.BeginTransactionAsync();await Tenant(holder,tx,tenant);
        await using(var cmd=new NpgsqlCommand("UPDATE integration.direct_connections SET state='disabled',version=version+1 WHERE tenant_id=$1 AND id=$2",holder,tx))
        {cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
        await using var blocked=new NpgsqlConnection(WorkerConnectionString);await blocked.OpenAsync();await using var blockedTx=await blocked.BeginTransactionAsync();await Tenant(blocked,blockedTx,tenant);
        await using var permit=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action($1,$2,$3)",blocked,blockedTx);
        foreach(var v in new[]{tenant,action,lease}) permit.Parameters.AddWithValue(v);
        var pending=permit.ExecuteScalarAsync();
        await using var observer=new NpgsqlConnection(db.MigrationConnectionString);await observer.OpenAsync();
        var deadline=DateTime.UtcNow.AddSeconds(10);bool waiting=false;
        while(DateTime.UtcNow<deadline)
        {
            await using var q=new NpgsqlCommand("SELECT cardinality(pg_blocking_pids($1)) > 0",observer);q.Parameters.AddWithValue(blocked.ProcessID);
            if ((bool)(await q.ExecuteScalarAsync())!) { waiting=true;break; }
            await Task.Delay(50);
        }
        Assert.True(waiting);await tx.CommitAsync();Assert.Equal("inactive",await pending);await blockedTx.CommitAsync();
        Assert.Equal(0,await Count("integration.direct_action_attempt",tenant));
    }

    [Fact] public Task WorkerPollDispatchesOnlyAuthorizedTenant() => RunWorkerPoll(0);
    [Fact] public Task WorkerShutdownPreservesLease() => RunWorkerPoll(1);
    [Fact] public Task ReceiverOfflineRecoveryPreservesUnknownWithoutResend() => RunWorkerPoll(2);
    private async Task RunWorkerPoll(int scenario)
    {
        bool shutdown=scenario==1, offline=scenario==2;
        await using var server=new ManifestHttpsFixture(async ctx=>{if(offline)ctx.Response.StatusCode=503;else await ctx.Response.WriteAsync("{}");});await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'synthetic','https://demo.example.net','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/manifest','/email','{}','{}')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();
            }
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString)){await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);await tx.CommitAsync();}
            using var reader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"synthetic-key"u8.ToArray());
            var login="action_poll_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");
            await using(var admin=new NpgsqlConnection(db.AdminConnectionString)){await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");}
            await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(login)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(login)}");
                await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);await Authorize(owner,tx,tenant,login);await tx.CommitAsync();
            }
            var cs=new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString;
            await using var source=NpgsqlDataSource.Create(cs);
            await using(var c=await source.OpenConnectionAsync())await DirectActionWorkerRoleGrants.ValidateSelfAsync(c,default);
            var store=new OpenBaoDirectSecretStore(reader,tenant,connection,"outbound-api-key",new SecretLogger());
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task BeforeDial(CancellationToken token) {entered.TrySetResult();await Task.Delay(Timeout.InfiniteTimeSpan,token);}
            var service=new DirectActionWorker(source,()=>new DirectActionDispatcher(source,transit,server.Policy(beforeDial:shutdown?BeforeDial:null),(t,c)=>store),Microsoft.Extensions.Logging.Abstractions.NullLogger<DirectActionWorker>.Instance);
            using var stop=new CancellationTokenSource();
            var run=service.RunOnceAsync(stop.Token);
            if(shutdown){await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));stop.Cancel();}
            try{await run;}catch(OperationCanceledException) when(shutdown){}
            Assert.Equal(shutdown?0:1,server.Requests);Assert.Equal(1,await Count("integration.direct_action_attempt",tenant));Assert.Equal(0,await Count("integration.direct_action_attempt",other));
            if(scenario==2){offline=false;await service.RunOnceAsync(default);Assert.Equal(1,server.Requests);Assert.Equal(1,await Count("integration.direct_action_attempt",tenant));}
            await using var check=new NpgsqlConnection(db.MigrationConnectionString);await check.OpenAsync();await using var checkTx=await check.BeginTransactionAsync();await Tenant(check,checkTx,tenant);
            await using var state=new NpgsqlCommand("SELECT state FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2",check,checkTx);state.Parameters.AddWithValue(tenant);state.Parameters.AddWithValue(prepared.Intent!.ActionId);Assert.Equal("outcome_unknown",await state.ExecuteScalarAsync());
        }
        finally{await fixture.DisposeAsync();}
    }

    [Fact] public async Task DispatcherClaimsTenantWorkWithToken()
    {
        var (_,action)=await Seed();await using var source=NpgsqlDataSource.Create(WorkerConnectionString);
        var dispatcher=new Platform.Infrastructure.Integrations.DirectActionDispatcher(source);
        var claim=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(30),default);
        Assert.NotNull(claim);Assert.Equal(action,claim.ActionId);Assert.NotEqual(Guid.Empty,claim.LeaseToken);
        var denied=await Assert.ThrowsAsync<DirectActionDispatchException>(()=>dispatcher.ClaimAsync(other,"fixture",TimeSpan.FromSeconds(30),default));Assert.Equal("DIRECT_ACTION_STORAGE_UNAVAILABLE",denied.Message);
    }

    [Theory] [InlineData(true,false,false,false,false)] [InlineData(false,false,false,false,false)] [InlineData(false,true,false,false,false)] [InlineData(false,false,true,false,false)] [InlineData(false,false,false,true,false)] [InlineData(false,false,false,false,true)]
    public async Task DisableBeforePermitPreventsNetworkAfterCredentialWait(bool disable, bool disableAfterPermit, bool rotate, bool outage, bool invalid)
    {
        string? receivedKey=null,receivedBody=null;
        await using var server=new ManifestHttpsFixture(async ctx=>{receivedKey=ctx.Request.Headers["X-API-Key"];receivedBody=await new StreamReader(ctx.Request.Body).ReadToEndAsync();await ctx.Response.WriteAsync("{}");});await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'synthetic','https://demo.example.net','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/manifest','/email','{}','{}')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);
                await tx.CommitAsync();
            }
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,invalid ? "{"u8.ToArray() : "{\"message\":\"payload-canary\"}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString)) {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);await tx.CommitAsync();}
            using var reader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"synthetic-key"u8.ToArray());
            var captured=new SecretLogger();
            var store=new OpenBaoDirectSecretStore(reader,tenant,connection,"outbound-api-key",captured);
            var action=prepared.Intent!.ActionId;var secret=new DelayedSecret(store,outage);
            var login="action_dispatch_fixture_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");
            await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
            {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");}
            await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(login)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(login)}");
                await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);await Authorize(owner,tx,tenant,login);await tx.CommitAsync();
            }
            var cs=new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString;
            await using(var restricted=new NpgsqlConnection(cs))
            {await restricted.OpenAsync();await using var forbidden=new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox",restricted);var error=await Assert.ThrowsAsync<PostgresException>(()=>forbidden.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);}
            await using var source=NpgsqlDataSource.Create(cs);
            var dialEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dialResume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task BeforeDial(CancellationToken token) {dialEntered.TrySetResult();await dialResume.Task.WaitAsync(token);}
            var dispatcher=new DirectActionDispatcher(source,transit,server.Policy(beforeDial:disableAfterPermit?BeforeDial:null),(t,c)=>secret);
            var claim=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(claim);
            var denied=await dispatcher.DispatchAsync(other,action,claim.LeaseToken,default);
            Assert.Equal("unavailable",denied.Status);Assert.False(secret.Entered.Task.IsCompleted);
            var delivery=dispatcher.DispatchAsync(tenant,action,claim.LeaseToken,default);await secret.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if(disable)
                await using(var c=new NpgsqlConnection(db.MigrationConnectionString)) {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);await using var cmd=new NpgsqlCommand("UPDATE integration.direct_connections SET state='disabled',version=version+1 WHERE tenant_id=$1 AND id=$2",c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();await tx.CommitAsync();}
            if(rotate)
            {
                await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"SELECT version FROM integration.direct_connections WHERE tenant_id=$1 AND id=$2 FOR UPDATE", "INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) SELECT tenant_id,connection_id,reference_id,gen_random_uuid(),'fixture','fixture',slot,decode(repeat('00',32),'hex'),1,'published' FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2 AND slot='outbound-api-key'", "UPDATE integration.direct_credential_bindings SET status='revoked' WHERE tenant_id=$1 AND connection_id=$2 AND slot='outbound-api-key'", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',2,gen_random_uuid(),'active')", "UPDATE integration.direct_connections SET version=version+1 WHERE tenant_id=$1 AND id=$2"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}await tx.CommitAsync();
            }
            secret.Resume.TrySetResult();
            if(disableAfterPermit)
            {
                await dialEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(1,await Count("integration.direct_action_attempt",tenant));Assert.Equal(0,server.Requests);
                await using(var c=new NpgsqlConnection(db.MigrationConnectionString)) {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);await using var cmd=new NpgsqlCommand("UPDATE integration.direct_connections SET state='disabled',version=version+1 WHERE tenant_id=$1 AND id=$2",c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();await tx.CommitAsync();}
                dialResume.TrySetResult();
            }
            var result=await delivery.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotEqual(Guid.Empty,result.CorrelationId);
            if(invalid) {Assert.Equal("terminal_failed",result.Status);Assert.Equal("DIRECT_ACTION_INPUT_INVALID",result.Reason);Assert.Equal(0,server.Requests);Assert.Equal(0,await Count("integration.direct_action_attempt",tenant));
                await using var verify=new NpgsqlConnection(db.MigrationConnectionString);await verify.OpenAsync();await using var vtx=await verify.BeginTransactionAsync();await Tenant(verify,vtx,tenant);
                await using var query=new NpgsqlCommand("SELECT state FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2",verify,vtx);query.Parameters.AddWithValue(tenant);query.Parameters.AddWithValue(action);Assert.Equal("terminal_failed",await query.ExecuteScalarAsync());await vtx.CommitAsync();}
            else if(outage) {Assert.Equal("unavailable",result.Status);Assert.Equal(0,server.Requests);Assert.Equal(0,await Count("integration.direct_action_attempt",tenant));
                await using var verify=new NpgsqlConnection(db.MigrationConnectionString);await verify.OpenAsync();await using var vtx=await verify.BeginTransactionAsync();await Tenant(verify,vtx,tenant);
                await using var query=new NpgsqlCommand("SELECT state FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2",verify,vtx);query.Parameters.AddWithValue(tenant);query.Parameters.AddWithValue(action);Assert.Equal("pending",await query.ExecuteScalarAsync());await vtx.CommitAsync();}
            else if(disable || rotate) {Assert.Equal("inactive",result.Status);Assert.Equal(0,server.Requests);Assert.Equal(0,await Count("integration.direct_action_attempt",tenant));}
            else {Assert.Equal("outcome_unknown",result.Status);Assert.Equal(200,result.HttpStatus);Assert.Equal(1,server.Requests);Assert.Equal("synthetic-key",receivedKey);Assert.Equal("{\"message\":\"payload-canary\"}",receivedBody);Assert.Equal(1,await Count("integration.direct_action_attempt",tenant));
                await using var verify=new NpgsqlConnection(db.MigrationConnectionString);await verify.OpenAsync();await using var vtx=await verify.BeginTransactionAsync();await Tenant(verify,vtx,tenant);
                await using var query=new NpgsqlCommand("SELECT state FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2",verify,vtx);query.Parameters.AddWithValue(tenant);query.Parameters.AddWithValue(action);Assert.Equal("outcome_unknown",await query.ExecuteScalarAsync());await vtx.CommitAsync();}
            var observable=result.ToString()+string.Join("\n",captured.Messages);
            Assert.DoesNotContain("synthetic-key",observable);Assert.DoesNotContain("payload-canary",observable);
        }
        finally {await fixture.DisposeAsync();}
    }
    [Fact]
    public async Task PermanentFirstSendAlwaysUsesPinnedActionKey()
    {
        string? receivedId=null; string? receivedBody=null;
        await using var server=new ManifestHttpsFixture(async ctx=>{
            receivedId=ctx.Request.Headers["Idempotency-Key"].ToString();
            receivedBody=await new StreamReader(ctx.Request.Body).ReadToEndAsync();
            await ctx.Response.WriteAsync("{}");
        }); await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,permanent_dedup_v1) VALUES($1,$2,1,'POST','/manifest','/email','{}','{}',true)", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();}
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{\"synthetic\":true}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);
                await tx.CommitAsync();}
            using var keyReader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-key"u8.ToArray());
            var store=new OpenBaoDirectSecretStore(keyReader,tenant,connection,"outbound-api-key",new SecretLogger());
            await using var source=NpgsqlDataSource.Create(WorkerConnectionString);
            var dispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
            var claim=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(claim);
            var result=await dispatcher.DispatchAsync(tenant,claim.ActionId,claim.LeaseToken,default);
            Assert.Equal("outcome_unknown",result.Status);
            Assert.Equal(prepared.Intent!.ActionId.ToString("D"),receivedId);
            Assert.Equal("{\"synthetic\":true}",receivedBody);
            Assert.Equal(1,server.Requests);
        }
        finally {await fixture.DisposeAsync();}
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermanentRedirectOrOversizedResponseIsNeverRetried(bool oversized)
    {
        await using var server=new ManifestHttpsFixture(async ctx=>{
            if(oversized) await ctx.Response.WriteAsync(new string('x',256*1024+1));
            else {ctx.Response.StatusCode=302;ctx.Response.Headers.Location="https://other.example.test/";}
        }); await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,permanent_dedup_v1) VALUES($1,$2,1,'POST','/manifest','/email','{}','{}',true)", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();}
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{\"synthetic\":true}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);
                await tx.CommitAsync();}
            using var keyReader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-key"u8.ToArray());
            var store=new OpenBaoDirectSecretStore(keyReader,tenant,connection,"outbound-api-key",new SecretLogger());
            await using var source=NpgsqlDataSource.Create(WorkerConnectionString);
            var dispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
            var claim=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(claim);
            var result=await dispatcher.DispatchAsync(tenant,claim.ActionId,claim.LeaseToken,default);
            Assert.Equal("outcome_unknown",result.Status);
            await Task.Delay(TimeSpan.FromMilliseconds(1100));
            Assert.Null(await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default));
            Assert.Equal(1,server.Requests);
        }
        finally {await fixture.DisposeAsync();}
    }

    [Fact]
    public async Task IndependentReceiverCommitThenTimeoutRestartRetriesOnce()
    {
        await using var server=new PermanentReceiverProcessFixture(firstTimeout:true); await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,completion_guarantee,permanent_dedup_v1) VALUES($1,$2,1,'POST','/action','/email','{}','{}','synchronous_effect',true)", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();}
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{\"synthetic\":true}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);
                await tx.CommitAsync();}
            using var keyReader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-a"u8.ToArray());
            var store=new OpenBaoDirectSecretStore(keyReader,tenant,connection,"outbound-api-key",new SecretLogger());
            await using var source=NpgsqlDataSource.Create(WorkerConnectionString);
            var dispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
            var claim=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(claim);
            var result=await dispatcher.DispatchAsync(tenant,claim.ActionId,claim.LeaseToken,default);
            Assert.Equal("retry_wait",result.Status);
            await server.RestartAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(1100));
            var retry=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(retry);
            Assert.Equal(prepared.Intent!.ActionId,retry.ActionId);
            var final=await dispatcher.DispatchAsync(tenant,retry.ActionId,retry.LeaseToken,default);
            Assert.Equal("succeeded",final.Status);
            var evidence=await server.ReadEvidenceAsync();
            Assert.Equal(2,evidence.Requests);Assert.Equal(1,evidence.Effects);
            Assert.Equal(prepared.Intent.ActionId.ToString("D"),evidence.ActionId);
        }
        finally {await fixture.DisposeAsync();}
    }

    [Fact]
    public async Task IndependentReceiverCommitThenLostAckRetriesOnce()
    {
        await using var server=new PermanentReceiverProcessFixture(firstTimeout:false,firstDropAck:true); await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,completion_guarantee,permanent_dedup_v1) VALUES($1,$2,1,'POST','/action','/email','{}','{}','synchronous_effect',true)", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();}
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{\"synthetic\":true}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);
                await tx.CommitAsync();}
            using var keyReader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-a"u8.ToArray());
            var store=new OpenBaoDirectSecretStore(keyReader,tenant,connection,"outbound-api-key",new SecretLogger());
            var login="permanent_worker_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");
            await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
            {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");}
            await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(login)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(login)}");
                await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);await Authorize(owner,tx,tenant,login);await tx.CommitAsync();
            }
            var cs=new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString;
            await using(var restricted=new NpgsqlConnection(cs))
            {await restricted.OpenAsync();await DirectActionWorkerRoleGrants.ValidateSelfAsync(restricted,CancellationToken.None);
                await using var forbidden=new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox",restricted);
                var denied=await Assert.ThrowsAsync<PostgresException>(()=>forbidden.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);}
            await using var source=NpgsqlDataSource.Create(cs);
            var dispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
            var claim=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(claim);
            var result=await dispatcher.DispatchAsync(tenant,claim.ActionId,claim.LeaseToken,default);
            Assert.Equal("retry_wait",result.Status);
            await server.RestartAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(1100));
            var retry=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(retry);
            Assert.Equal(prepared.Intent!.ActionId,retry.ActionId);
            var final=await dispatcher.DispatchAsync(tenant,retry.ActionId,retry.LeaseToken,default);
            Assert.Equal("succeeded",final.Status);
            var evidence=await server.ReadEvidenceAsync();
            Assert.Equal(2,evidence.Requests);Assert.Equal(1,evidence.Effects);
            Assert.Equal(prepared.Intent.ActionId.ToString("D"),evidence.ActionId);
        }
        finally {await fixture.DisposeAsync();}
    }

    [Fact]
    public async Task IndependentReceiverOldPermitCanResumeWithoutDuplicateEffect()
    {
        await using var server=new PermanentReceiverProcessFixture(firstTimeout:false); await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,completion_guarantee,permanent_dedup_v1) VALUES($1,$2,1,'POST','/action','/email','{}','{}','synchronous_effect',true)", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();}
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{\"synthetic\":true}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);
                await tx.CommitAsync();}
            using var keyReader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-a"u8.ToArray());
            var store=new OpenBaoDirectSecretStore(keyReader,tenant,connection,"outbound-api-key",new SecretLogger());
            await using var source=NpgsqlDataSource.Create(WorkerConnectionString);
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task BeforeDial(CancellationToken token) {entered.TrySetResult();await resume.Task.WaitAsync(token);}
            var oldDispatcher=new DirectActionDispatcher(source,transit,server.Policy(BeforeDial),(_,_)=>store);
            var newDispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
            var first=await oldDispatcher.ClaimAsync(tenant,"old",TimeSpan.FromSeconds(60),default);Assert.NotNull(first);
            var oldResult=oldDispatcher.DispatchAsync(tenant,first.ActionId,first.LeaseToken,default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                await using(var expire=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE (tenant_id,id)=($1,$2)",c,tx))
                {expire.Parameters.AddWithValue(tenant);expire.Parameters.AddWithValue(first.ActionId);await expire.ExecuteNonQueryAsync();}
                await tx.CommitAsync();}
            await using(var c=new NpgsqlConnection(WorkerConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                await using var recover=new NpgsqlCommand("SELECT platform.recover_direct_action($1,$2)",c,tx);
                recover.Parameters.AddWithValue(tenant);recover.Parameters.AddWithValue(first.ActionId);Assert.Equal("retry_wait",await recover.ExecuteScalarAsync());await tx.CommitAsync();}
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                await using var due=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET retry_due=clock_timestamp()-interval '1 second' WHERE (tenant_id,id)=($1,$2)",c,tx);
                due.Parameters.AddWithValue(tenant);due.Parameters.AddWithValue(first.ActionId);await due.ExecuteNonQueryAsync();await tx.CommitAsync();}
            var second=await newDispatcher.ClaimAsync(tenant,"new",TimeSpan.FromSeconds(60),default);Assert.NotNull(second);
            Assert.Equal(first.ActionId,second.ActionId);
            Assert.Equal("succeeded",(await newDispatcher.DispatchAsync(tenant,second.ActionId,second.LeaseToken,default)).Status);
            resume.TrySetResult();
            Assert.Equal("outcome_unknown",(await oldResult.WaitAsync(TimeSpan.FromSeconds(15))).Status);
            var evidence=await server.ReadEvidenceAsync();
            Assert.Equal(2,evidence.Requests);Assert.Equal(1,evidence.Effects);
            Assert.Equal(prepared.Intent.ActionId.ToString("D"),evidence.ActionId);
        }
        finally {await fixture.DisposeAsync();}
    }

    [Fact]
    public async Task IndependentReceiverReconciledWhileOldPermitWaitsUsesRestrictedWorker()
    {
        await using var server=new PermanentReceiverProcessFixture(firstTimeout:false); await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,completion_guarantee,permanent_dedup_v1) VALUES($1,$2,1,'POST','/action','/email','{}','{}','synchronous_effect',true)", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();}
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{\"synthetic\":true}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);
                await tx.CommitAsync();}
            using var keyReader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-a"u8.ToArray());
            var store=new OpenBaoDirectSecretStore(keyReader,tenant,connection,"outbound-api-key",new SecretLogger());
            var login="permanent_worker_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");
            await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
            {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");}
            await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(login)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(login)}");
                await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);await Authorize(owner,tx,tenant,login);await tx.CommitAsync();
            }
            var cs=new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString;
            await using(var restricted=new NpgsqlConnection(cs))
            {await restricted.OpenAsync();await DirectActionWorkerRoleGrants.ValidateSelfAsync(restricted,CancellationToken.None);
                await using var forbidden=new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox",restricted);
                var denied=await Assert.ThrowsAsync<PostgresException>(()=>forbidden.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);}
            await using var source=NpgsqlDataSource.Create(cs);
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task BeforeDial(CancellationToken token) {entered.TrySetResult();await resume.Task.WaitAsync(token);}
            var oldDispatcher=new DirectActionDispatcher(source,transit,server.Policy(BeforeDial),(_,_)=>store);
            var newDispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
            var first=await oldDispatcher.ClaimAsync(tenant,"old",TimeSpan.FromSeconds(60),default);Assert.NotNull(first);
            var oldResult=oldDispatcher.DispatchAsync(tenant,first.ActionId,first.LeaseToken,default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                await using(var expire=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE (tenant_id,id)=($1,$2)",c,tx))
                {expire.Parameters.AddWithValue(tenant);expire.Parameters.AddWithValue(first.ActionId);await expire.ExecuteNonQueryAsync();}
                await tx.CommitAsync();}
            await using(var worker=new NpgsqlConnection(WorkerConnectionString))
            {await worker.OpenAsync();await using var workerTx=await worker.BeginTransactionAsync();await Tenant(worker,workerTx,tenant);
                await using var recover=new NpgsqlCommand("SELECT platform.recover_direct_action($1,$2)",worker,workerTx);
                recover.Parameters.AddWithValue(tenant);recover.Parameters.AddWithValue(first.ActionId);Assert.Equal("retry_wait",await recover.ExecuteScalarAsync());await workerTx.CommitAsync();}
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                // Simulate a separately detected unknown outcome while the old permit holder is paused.
                await using(var unknown=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET state='outcome_unknown',retry_due=NULL WHERE (tenant_id,id)=($1,$2)",c,tx))
                {unknown.Parameters.AddWithValue(tenant);unknown.Parameters.AddWithValue(first.ActionId);await unknown.ExecuteNonQueryAsync();}await tx.CommitAsync();}
            var actionPath=$"/api/v1/integrations/actions/{first.ActionId:D}";
            using var status=await Send(HttpMethod.Get,actionPath,scope:"integrations.install");Assert.Equal(System.Net.HttpStatusCode.OK,status.StatusCode);
            var expected=status.Headers.ETag!.ToString();var operation=Guid.NewGuid().ToString("D");
            const string decision="{\"outcome\":\"confirmed_not_applied\",\"reason\":\"Verified independently\"}";
            using var reconciled=await Send(HttpMethod.Post,actionPath+"/reconciliation",decision,match:[expected],idempotencyKeys:[operation],scope:"integrations.install");
            Assert.Equal(System.Net.HttpStatusCode.OK,reconciled.StatusCode);
            using var replay=await Send(HttpMethod.Post,actionPath+"/reconciliation",decision,match:[expected],idempotencyKeys:[operation],scope:"integrations.install");
            Assert.Equal(System.Net.HttpStatusCode.OK,replay.StatusCode);
            Assert.Equal(1,await Count("integration.direct_action_reconciliation",tenant));
            var second=await newDispatcher.ClaimAsync(tenant,"new",TimeSpan.FromSeconds(60),default);Assert.NotNull(second);
            Assert.Equal(first.ActionId,second.ActionId);
            Assert.Equal("succeeded",(await newDispatcher.DispatchAsync(tenant,second.ActionId,second.LeaseToken,default)).Status);
            resume.TrySetResult();
            Assert.Equal("outcome_unknown",(await oldResult.WaitAsync(TimeSpan.FromSeconds(15))).Status);
            var evidence=await server.ReadEvidenceAsync();
            Assert.Equal(2,evidence.Requests);Assert.Equal(1,evidence.Effects);
            Assert.Equal(prepared.Intent.ActionId.ToString("D"),evidence.ActionId);
        }
        finally {await fixture.DisposeAsync();}
    }

    [Fact]
    public async Task LostPermitCommitAckRecoversSameActionWithRestrictedWorker()
    {
        await using var server=new PermanentReceiverProcessFixture(firstTimeout:false); await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,completion_guarantee,permanent_dedup_v1) VALUES($1,$2,1,'POST','/action','/email','{}','{}','synchronous_effect',true)", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();}
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{\"synthetic\":true}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);
                await tx.CommitAsync();}
            using var keyReader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-a"u8.ToArray());
            var store=new OpenBaoDirectSecretStore(keyReader,tenant,connection,"outbound-api-key",new SecretLogger());
            var login="permanent_worker_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");
            await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
            {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");}
            await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(login)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(login)}");
                await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);await Authorize(owner,tx,tenant,login);await tx.CommitAsync();
            }
            var cs=new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString;
            await using(var restricted=new NpgsqlConnection(cs))
            {await restricted.OpenAsync();await DirectActionWorkerRoleGrants.ValidateSelfAsync(restricted,CancellationToken.None);
                await using var forbidden=new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox",restricted);
                var denied=await Assert.ThrowsAsync<PostgresException>(()=>forbidden.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);}
            var direct=new NpgsqlConnectionStringBuilder(cs);
            await using var proxy=new PgCommitAckDropProxy(direct.Host!,direct.Port,dropCommitNumber:3);
            await proxy.StartAsync();
            direct.Host="127.0.0.1";direct.Port=proxy.Port;direct.SslMode=SslMode.Disable;direct.Pooling=false;
            await using var source=NpgsqlDataSource.Create(direct.ConnectionString);
            var dispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
            var first=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(first);
            var firstResult=await dispatcher.DispatchAsync(tenant,first.ActionId,first.LeaseToken,default);
            Assert.True(firstResult.Status=="outcome_unknown", $"status={firstResult.Status} reason={firstResult.Reason} commits={proxy.CommitsSeen} dropped={proxy.HasDropped}");
            Assert.True(await proxy.DroppedCommit.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(1,await Count("integration.direct_action_attempt",tenant));
            var before=await server.ReadEvidenceAsync();Assert.Equal(0,before.Requests);Assert.Equal(0,before.Effects);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                await using(var expire=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE (tenant_id,id)=($1,$2)",c,tx))
                {expire.Parameters.AddWithValue(tenant);expire.Parameters.AddWithValue(first.ActionId);await expire.ExecuteNonQueryAsync();}
                await tx.CommitAsync();}
            await using(var worker=new NpgsqlConnection(WorkerConnectionString))
            {await worker.OpenAsync();await using var workerTx=await worker.BeginTransactionAsync();await Tenant(worker,workerTx,tenant);
                await using var recover=new NpgsqlCommand("SELECT platform.recover_direct_action($1,$2)",worker,workerTx);
                recover.Parameters.AddWithValue(tenant);recover.Parameters.AddWithValue(first.ActionId);Assert.Equal("retry_wait",await recover.ExecuteScalarAsync());await workerTx.CommitAsync();}
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                await using(var due=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET retry_due=clock_timestamp()-interval '1 second' WHERE (tenant_id,id)=($1,$2)",c,tx))
                {due.Parameters.AddWithValue(tenant);due.Parameters.AddWithValue(first.ActionId);await due.ExecuteNonQueryAsync();}await tx.CommitAsync();}
            var second=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(second);Assert.Equal(first.ActionId,second.ActionId);
            Assert.Equal("succeeded",(await dispatcher.DispatchAsync(tenant,second.ActionId,second.LeaseToken,default)).Status);
            var evidence=await server.ReadEvidenceAsync();
            Assert.Equal(1,evidence.Requests);Assert.Equal(1,evidence.Effects);
            Assert.Equal(prepared.Intent.ActionId.ToString("D"),evidence.ActionId);
        }
        finally {await fixture.DisposeAsync();}
    }

    [Fact]
    public async Task IndependentReceiverEffectSurvivesLocalOutcomeWriteFailure()
    {
        await using var server=new PermanentReceiverProcessFixture(firstTimeout:true); await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,completion_guarantee,permanent_dedup_v1) VALUES($1,$2,1,'POST','/action','/email','{}','{}','synchronous_effect',true)", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();}
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{\"synthetic\":true}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);
                await tx.CommitAsync();}
            using var keyReader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-a"u8.ToArray());
            var store=new OpenBaoDirectSecretStore(keyReader,tenant,connection,"outbound-api-key",new SecretLogger());
            var login="permanent_worker_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");
            await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
            {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");}
            await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(login)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(login)}");
                await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);await Authorize(owner,tx,tenant,login);await tx.CommitAsync();
            }
            var cs=new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString;
            await using(var restricted=new NpgsqlConnection(cs))
            {await restricted.OpenAsync();await DirectActionWorkerRoleGrants.ValidateSelfAsync(restricted,CancellationToken.None);
                await using var forbidden=new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox",restricted);
                var denied=await Assert.ThrowsAsync<PostgresException>(()=>forbidden.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);}
            await using var source=NpgsqlDataSource.Create(cs);
            var dispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
            var first=await dispatcher.ClaimAsync(tenant,"first",TimeSpan.FromSeconds(60),default);Assert.NotNull(first);
            var delivery=dispatcher.DispatchAsync(tenant,first.ActionId,first.LeaseToken,default);
            var until=System.Diagnostics.Stopwatch.StartNew();var effectSeen=false;
            while(until.Elapsed<TimeSpan.FromSeconds(5))
            {
                try {var observed=await server.ReadEvidenceAsync();if(observed.Effects==1){effectSeen=true;break;}}
                catch(InvalidOperationException) { }
                await Task.Delay(50);
            }
            Assert.True(effectSeen);
            await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"REVOKE EXECUTE ON FUNCTION platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid) FROM {PostgresFixture.Quote(login)}");}
            var firstResult=await delivery.WaitAsync(TimeSpan.FromSeconds(15));Assert.Equal("outcome_unknown",firstResult.Status);
            await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"GRANT EXECUTE ON FUNCTION platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid) TO {PostgresFixture.Quote(login)}");
                await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);
                await using(var expire=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE (tenant_id,id)=($1,$2)",owner,tx))
                {expire.Parameters.AddWithValue(tenant);expire.Parameters.AddWithValue(first.ActionId);await expire.ExecuteNonQueryAsync();}
                await tx.CommitAsync();}
            await using(var worker=new NpgsqlConnection(WorkerConnectionString))
            {await worker.OpenAsync();await using var workerTx=await worker.BeginTransactionAsync();await Tenant(worker,workerTx,tenant);
                await using var recover=new NpgsqlCommand("SELECT platform.recover_direct_action($1,$2)",worker,workerTx);
                recover.Parameters.AddWithValue(tenant);recover.Parameters.AddWithValue(first.ActionId);Assert.Equal("retry_wait",await recover.ExecuteScalarAsync());await workerTx.CommitAsync();}
            await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);
                await using(var due=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET retry_due=clock_timestamp()-interval '1 second' WHERE (tenant_id,id)=($1,$2)",owner,tx))
                {due.Parameters.AddWithValue(tenant);due.Parameters.AddWithValue(first.ActionId);await due.ExecuteNonQueryAsync();}await tx.CommitAsync();}
            await server.RestartAsync();
            var second=await dispatcher.ClaimAsync(tenant,"second",TimeSpan.FromSeconds(60),default);Assert.NotNull(second);Assert.Equal(first.ActionId,second.ActionId);
            Assert.Equal("succeeded",(await dispatcher.DispatchAsync(tenant,second.ActionId,second.LeaseToken,default)).Status);
            var evidence=await server.ReadEvidenceAsync();
            Assert.Equal(2,evidence.Requests);Assert.Equal(1,evidence.Effects);
            Assert.Equal(prepared.Intent.ActionId.ToString("D"),evidence.ActionId);
        }
        finally {await fixture.DisposeAsync();}
    }

    [Theory]
    [InlineData(false,-365)]
    [InlineData(false,365)]
    [InlineData(true,0)]
    public async Task PermanentReceiverCommitThenRetryUsesSameKeyAndBodyOnceEffect(bool timeout,int clockOffsetDays)
    {
        const bool idempotent=true;
        var seen=new Dictionary<string,string>();var effects=0;var requests=0;
        await using var server=new ManifestHttpsFixture(async ctx=>{
            var id=ctx.Request.Headers["Idempotency-Key"].ToString();var payload=await new StreamReader(ctx.Request.Body).ReadToEndAsync();
            if(idempotent) Assert.False(string.IsNullOrEmpty(id));else {Assert.True(string.IsNullOrEmpty(id));id="unverified";}
            if(seen.TryGetValue(id,out var original)) Assert.Equal(original,payload);else {seen.Add(id,payload);effects++;}
            if(++requests==1) {if(timeout) await Task.Delay(TimeSpan.FromSeconds(12)); else ctx.Response.StatusCode=503;}
            await ctx.Response.WriteAsync("{}");
        });await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')", idempotent ? "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,completion_guarantee,permanent_dedup_v1) VALUES($1,$2,1,'POST','/manifest','/email','{}','{}','synchronous_effect',true)" : "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/manifest','/email','{}','{}')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();}
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{\"synthetic\":true}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString)){await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);
                await tx.CommitAsync();}
            using var reader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-key"u8.ToArray());
            var store=new OpenBaoDirectSecretStore(reader,tenant,connection,"outbound-api-key",new SecretLogger());
            await using var source=NpgsqlDataSource.Create(WorkerConnectionString);var dispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store,()=>DateTimeOffset.UtcNow.AddDays(clockOffsetDays));
            var first=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(first);
            var firstResult=await dispatcher.DispatchAsync(tenant,first.ActionId,first.LeaseToken,default);
            if(!idempotent)
            {
                Assert.Equal("outcome_unknown",firstResult.Status);await Task.Delay(TimeSpan.FromMilliseconds(1100));
                Assert.Null(await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default));Assert.Equal(1,requests);Assert.Equal(1,effects);return;
            }
            Assert.Equal("retry_wait",firstResult.Status);
            await Task.Delay(TimeSpan.FromMilliseconds(1100));
            var second=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(second);Assert.Equal(first.ActionId,second.ActionId);
            var secondResult=await dispatcher.DispatchAsync(tenant,second.ActionId,second.LeaseToken,default);Assert.Equal("succeeded",secondResult.Status);
            Assert.Equal(2,requests);Assert.Equal(1,effects);Assert.Single(seen);Assert.Equal(first.ActionId.ToString("D"),seen.Single().Key);
        }
        finally {await fixture.DisposeAsync();}
    }

    [Fact]
    public async Task Duplicate409AfterPriorPermitStaysUnknown()
    {
        const bool idempotent=true;
        const bool timeout=false;
        var seen=new Dictionary<string,string>();var effects=0;var requests=0;
        await using var server=new ManifestHttpsFixture(async ctx=>{
            var id=ctx.Request.Headers["Idempotency-Key"].ToString();var payload=await new StreamReader(ctx.Request.Body).ReadToEndAsync();
            if(idempotent) Assert.False(string.IsNullOrEmpty(id));else {Assert.True(string.IsNullOrEmpty(id));id="unverified";}
            if(seen.TryGetValue(id,out var original)) Assert.Equal(original,payload);else {seen.Add(id,payload);effects++;}
            if(++requests==1) {if(timeout) await Task.Delay(TimeSpan.FromSeconds(12)); else ctx.Response.StatusCode=503;} else ctx.Response.StatusCode=409;
            await ctx.Response.WriteAsync("{}");
        });await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')", idempotent ? "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,completion_guarantee,permanent_dedup_v1) VALUES($1,$2,1,'POST','/manifest','/email','{}','{}','synchronous_effect',true)" : "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/manifest','/email','{}','{}')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();}
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{\"synthetic\":true}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString)){await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);
                await tx.CommitAsync();}
            using var reader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-key"u8.ToArray());
            var store=new OpenBaoDirectSecretStore(reader,tenant,connection,"outbound-api-key",new SecretLogger());
            await using var source=NpgsqlDataSource.Create(WorkerConnectionString);var dispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
            var first=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(first);
            var firstResult=await dispatcher.DispatchAsync(tenant,first.ActionId,first.LeaseToken,default);
            if(!idempotent)
            {
                Assert.Equal("outcome_unknown",firstResult.Status);await Task.Delay(TimeSpan.FromMilliseconds(1100));
                Assert.Null(await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default));Assert.Equal(1,requests);Assert.Equal(1,effects);return;
            }
            Assert.Equal("retry_wait",firstResult.Status);
            await Task.Delay(TimeSpan.FromMilliseconds(1100));
            var second=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(second);Assert.Equal(first.ActionId,second.ActionId);
            var secondResult=await dispatcher.DispatchAsync(tenant,second.ActionId,second.LeaseToken,default);Assert.Equal("outcome_unknown",secondResult.Status);
            Assert.Equal(2,requests);Assert.Equal(1,effects);Assert.Single(seen);Assert.Equal(first.ActionId.ToString("D"),seen.Single().Key);
        }
        finally {await fixture.DisposeAsync();}
    }

    [Theory]
    [InlineData(false,true)]
    [InlineData(true,true)]
    [InlineData(true,false)]
    public async Task IdempotentReceiverCommitThen503RetriesSameKeyAndBodyOnceEffect(bool timeout,bool idempotent)
    {
        var seen=new Dictionary<string,string>();var effects=0;var requests=0;
        await using var server=new ManifestHttpsFixture(async ctx=>{
            var id=ctx.Request.Headers["Idempotency-Key"].ToString();var payload=await new StreamReader(ctx.Request.Body).ReadToEndAsync();
            if(idempotent) Assert.False(string.IsNullOrEmpty(id));else {Assert.True(string.IsNullOrEmpty(id));id="unverified";}
            if(seen.TryGetValue(id,out var original)) Assert.Equal(original,payload);else {seen.Add(id,payload);effects++;}
            if(++requests==1) {if(timeout) await Task.Delay(TimeSpan.FromSeconds(12)); else ctx.Response.StatusCode=503;}
            await ctx.Response.WriteAsync("{}");
        });await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')", idempotent ? "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,completion_guarantee,permanent_dedup_v1) VALUES($1,$2,1,'POST','/manifest','/email','{}','{}','synchronous_effect',true)" : "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/manifest','/email','{}','{}')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();}
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{\"synthetic\":true}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString)){await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);await tx.CommitAsync();}
            using var reader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-key"u8.ToArray());
            var store=new OpenBaoDirectSecretStore(reader,tenant,connection,"outbound-api-key",new SecretLogger());
            await using var source=NpgsqlDataSource.Create(WorkerConnectionString);var dispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
            var first=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(first);
            var firstResult=await dispatcher.DispatchAsync(tenant,first.ActionId,first.LeaseToken,default);
            if(!idempotent)
            {
                Assert.Equal("outcome_unknown",firstResult.Status);await Task.Delay(TimeSpan.FromMilliseconds(1100));
                Assert.Null(await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default));Assert.Equal(1,requests);Assert.Equal(1,effects);return;
            }
            Assert.Equal("retry_wait",firstResult.Status);
            await Task.Delay(TimeSpan.FromMilliseconds(1100));
            var second=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(second);Assert.Equal(first.ActionId,second.ActionId);
            var secondResult=await dispatcher.DispatchAsync(tenant,second.ActionId,second.LeaseToken,default);Assert.Equal("succeeded",secondResult.Status);
            Assert.Equal(2,requests);Assert.Equal(1,effects);Assert.Single(seen);Assert.Equal(first.ActionId.ToString("D"),seen.Single().Key);
        }
        finally {await fixture.DisposeAsync();}
    }

    [Theory]
    [InlineData(false,true)]
    [InlineData(true,true)]
    [InlineData(true,false)]
    public async Task ReceiverUncertaintyRemainsUnknownWithoutClockBound(bool timeout,bool idempotent)
    {
        var seen=new Dictionary<string,string>();var effects=0;var requests=0;
        await using var server=new ManifestHttpsFixture(async ctx=>{
            var id=ctx.Request.Headers["Idempotency-Key"].ToString();var payload=await new StreamReader(ctx.Request.Body).ReadToEndAsync();
            if(idempotent) Assert.False(string.IsNullOrEmpty(id));else {Assert.True(string.IsNullOrEmpty(id));id="unverified";}
            if(seen.TryGetValue(id,out var original)) Assert.Equal(original,payload);else {seen.Add(id,payload);effects++;}
            if(++requests==1) {if(timeout) await Task.Delay(TimeSpan.FromSeconds(12)); else ctx.Response.StatusCode=503;}
            await ctx.Response.WriteAsync("{}");
        });await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')", idempotent ? "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,delivery_guarantee,completion_guarantee,dedup_retention_seconds) VALUES($1,$2,1,'POST','/manifest','/email','{}','{}','receiver_idempotent','synchronous_effect',86400)" : "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/manifest','/email','{}','{}')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();}
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{\"synthetic\":true}"u8.ToArray(),default);Assert.True(prepared.Success);
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString)){await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);await tx.CommitAsync();}
            using var reader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-key"u8.ToArray());
            var store=new OpenBaoDirectSecretStore(reader,tenant,connection,"outbound-api-key",new SecretLogger());
            await using var source=NpgsqlDataSource.Create(WorkerConnectionString);var dispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
            var first=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(first);
            var firstResult=await dispatcher.DispatchAsync(tenant,first.ActionId,first.LeaseToken,default);
            Assert.Equal("outcome_unknown",firstResult.Status);await Task.Delay(TimeSpan.FromMilliseconds(1100));
            Assert.Null(await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default));Assert.Equal(1,requests);Assert.Equal(1,effects);
        }
        finally {await fixture.DisposeAsync();}
    }

    [Fact]
    public async Task RecoveryCannotAuthorizeSecondSendWhileOldPermitWaitsAtSocket()
    {
        await using var server=new ManifestHttpsFixture(ctx=>ctx.Response.WriteAsync("{}"));await server.StartAsync();
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var connection=Guid.NewGuid();var reference=Guid.NewGuid();
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
            {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/manifest','/email','{}','{}')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"})
                {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);await cmd.ExecuteNonQueryAsync();}
                await Authorize(c,tx,tenant,workerLogin);await Grant(c,tx,tenant,connection,true);await tx.CommitAsync();}
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{}"u8.ToArray(),default);Assert.True(prepared.Success);var action=prepared.Intent!.ActionId;
            await using(var c=new NpgsqlConnection(db.MigrationConnectionString)){await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent,default)).Status);await tx.CommitAsync();}
            using var keyReader=await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-key"u8.ToArray());
            var store=new OpenBaoDirectSecretStore(keyReader,tenant,connection,"outbound-api-key",new SecretLogger());
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task BeforeDial(CancellationToken token) {entered.TrySetResult();await resume.Task.WaitAsync(token);}
            await using var source=NpgsqlDataSource.Create(WorkerConnectionString);var dispatcher=new DirectActionDispatcher(source,transit,server.Policy(beforeDial:BeforeDial),(_,_)=>store);
            var claim=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(claim);
            var sending=dispatcher.DispatchAsync(tenant,action,claim.LeaseToken,default);await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                await using(var c=new NpgsqlConnection(db.MigrationConnectionString)) {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
                    await using(var expire=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",c,tx)){expire.Parameters.AddWithValue(tenant);expire.Parameters.AddWithValue(action);await expire.ExecuteNonQueryAsync();}
                    await tx.CommitAsync();}
                await using(var worker=new NpgsqlConnection(WorkerConnectionString)) {await worker.OpenAsync();await using var workerTx=await worker.BeginTransactionAsync();await Tenant(worker,workerTx,tenant);
                    await using var recover=new NpgsqlCommand("SELECT platform.recover_direct_action($1,$2)",worker,workerTx);recover.Parameters.AddWithValue(tenant);recover.Parameters.AddWithValue(action);Assert.Equal("outcome_unknown",await recover.ExecuteScalarAsync());await workerTx.CommitAsync();}
                var path=$"/api/v1/integrations/actions/{action:D}";using var status=await Send(HttpMethod.Get,path,scope:"integrations.install");Assert.Equal(System.Net.HttpStatusCode.OK,status.StatusCode);var etag=status.Headers.ETag!.ToString();
                using var reconcile=await Send(HttpMethod.Post,path+"/reconciliation","{\"outcome\":\"confirmed_not_applied\",\"reason\":\"Checked receiver\"}",match:[etag],idempotencyKeys:[Guid.NewGuid().ToString("D")],scope:"integrations.install");
                await Problem(reconcile,System.Net.HttpStatusCode.Conflict,"ACTION_RECONCILIATION_FENCING_REQUIRED");
                Assert.Null(await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(30),default));Assert.Equal(0,server.Requests);
            }
            finally {resume.TrySetResult();}
            await sending.WaitAsync(TimeSpan.FromSeconds(15));Assert.Equal(1,server.Requests);
            Assert.Null(await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(30),default));
        }
        finally {await fixture.DisposeAsync();}
    }

    private sealed class SecretLogger : ILogger<OpenBaoDirectSecretStore>
    {
        internal readonly List<string> Messages=[];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> formatter) => Messages.Add(formatter(state,error));
    }
    private sealed class DelayedSecret(IDirectOperationSecretStore inner, bool outage=false) : IDirectOperationSecretStore
    {
        internal readonly TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously), Resume=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<SecretResult> ReadAsync(Guid operation,CancellationToken ct) {Entered.TrySetResult();await Resume.Task.WaitAsync(ct);return outage ? new SecretResult(SecretStatus.Unavailable,"FIXTURE_UNAVAILABLE",Guid.NewGuid()) : await inner.ReadAsync(operation,ct);}
        public Task<SecretResult> CreateAsync(Guid operation,ReadOnlyMemory<byte> value,CancellationToken ct)=>throw new NotSupportedException();
    }

    [Fact] public async Task RollbackLeaseReaderRefusesActiveWork()
    {
        await using var legacy=new LegacyActionDatabase();await legacy.StartAsync("20261201087200_DirectActionLeaseRead");
        var action=await legacy.SeedActionAsync();
        var error=await Assert.ThrowsAsync<PostgresException>(()=>legacy.Migrator.MigrateAsync("20261201087100_DirectActionPermit"));
        Assert.Equal("DIRECT_ACTION_LEASE_ROLLBACK_UNSAFE",error.MessageText);
        await using var tx=await legacy.Owner.BeginTransactionAsync();await Tenant(legacy.Owner,tx,legacy.TenantId);
        await using var check=new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox WHERE (tenant_id,id)=($1,$2)",legacy.Owner,tx);
        check.Parameters.AddWithValue(legacy.TenantId);check.Parameters.AddWithValue(action);Assert.Equal(1L,await check.ExecuteScalarAsync());
    }

    [Fact] public async Task DisabledConnectionIsNotClaimed()
    {
        var (connection,_)=await Seed();
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
        await using(var disable=new NpgsqlCommand("UPDATE integration.direct_connections SET state='disabled',version=version+1 WHERE tenant_id=$1 AND id=$2",c,tx)) {disable.Parameters.AddWithValue(tenant);disable.Parameters.AddWithValue(connection);await disable.ExecuteNonQueryAsync();}
        await tx.CommitAsync();
        await using var worker=new NpgsqlConnection(WorkerConnectionString);await worker.OpenAsync();await using var workerTx=await worker.BeginTransactionAsync();await Tenant(worker,workerTx,tenant);
        await using var claim=new NpgsqlCommand("SELECT count(*) FROM platform.claim_direct_action($1,'fixture',30)",worker,workerTx);claim.Parameters.AddWithValue(tenant);
        Assert.Equal(0L,await claim.ExecuteScalarAsync());await workerTx.CommitAsync();
    }
    [Fact] public async Task TenantBLoginCannotClaimTenantAByChangingSessionSetting()
    {
        var (_,action)=await Seed();var lease=await Claim(action);var login="tenant_b_fixture_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString)) {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString)) {await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(login)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(login)}");}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString)) {await owner.OpenAsync();await using var scope=await owner.BeginTransactionAsync();await Tenant(owner,scope,other);await Authorize(owner,scope,other,login);await scope.CommitAsync();}
        var cs=new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString;
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        await using(var allowed=await c.BeginTransactionAsync()) {await Tenant(c,allowed,other);await using var empty=new NpgsqlCommand("SELECT count(*) FROM platform.claim_direct_action($1,'fixture',30)",c,allowed);empty.Parameters.AddWithValue(other);Assert.Equal(0L,await empty.ExecuteScalarAsync());await allowed.CommitAsync();}
        await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
        await using var claim=new NpgsqlCommand("SELECT * FROM platform.claim_direct_action($1,'fixture',30)",c,tx);claim.Parameters.AddWithValue(tenant);
        var error=await Assert.ThrowsAsync<PostgresException>(()=>claim.ExecuteNonQueryAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);
        await tx.RollbackAsync();
        foreach(var function in new[]{"platform.read_direct_action_lease", "platform.permit_direct_action"})
        {
            await using var attempt=await c.BeginTransactionAsync();await Tenant(c,attempt,tenant);
            await using var call=new NpgsqlCommand($"SELECT * FROM {function}($1,$2,$3)",c,attempt);
            foreach(var v in new[]{tenant,action,lease}) call.Parameters.AddWithValue(v);
            var rejected=await Assert.ThrowsAsync<PostgresException>(()=>call.ExecuteNonQueryAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,rejected.SqlState);
        }
    }

    [Fact] public async Task RevokedActionGrantBeforePermitPreventsSend()
    {
        var (connection,action)=await Seed();var lease=await Claim(action);
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);
        await Grant(owner,tx,tenant,connection,false);
        var waiting=Permit(action,lease,tenant);
        await using var observer=new NpgsqlConnection(db.AdminConnectionString);await observer.OpenAsync();
        var deadline=DateTime.UtcNow.AddSeconds(20);bool blocked=false;
        while(DateTime.UtcNow<deadline)
        {
            await using var cmd=new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE wait_event_type='Lock' AND $1=ANY(pg_blocking_pids(pid)))",observer);cmd.Parameters.AddWithValue(owner.ProcessID);
            if((await cmd.ExecuteScalarAsync()) is true) {blocked=true;break;}
            Assert.False(waiting.IsCompleted);await Task.Delay(20);
        }
        Assert.True(blocked);await tx.CommitAsync();Assert.Equal("inactive",await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        await using(var reenable=await owner.BeginTransactionAsync()) {await Tenant(owner,reenable,tenant);await Grant(owner,reenable,tenant,connection,true);await reenable.CommitAsync();}
        Assert.Equal("inactive",await Permit(action,lease,tenant));Assert.Equal(0,await Count("integration.direct_action_attempt",tenant));
        Assert.Equal(3,await Count("integration.direct_action_grant_audit",tenant));
    }

    [Fact] public async Task DisabledConnectionLockPreventsConcurrentClaim()
    {
        var (connection,_)=await Seed();
        await using var disabler=new NpgsqlConnection(db.MigrationConnectionString);await disabler.OpenAsync();await using var tx=await disabler.BeginTransactionAsync();await Tenant(disabler,tx,tenant);
        await using(var cmd=new NpgsqlCommand("UPDATE integration.direct_connections SET state='disabled',version=version+1 WHERE tenant_id=$1 AND id=$2",disabler,tx)) {cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
        await using var source=NpgsqlDataSource.Create(WorkerConnectionString);var dispatcher=new DirectActionDispatcher(source);
        Assert.Null(await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(30),default));
        await tx.CommitAsync();Assert.Null(await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(30),default));
    }

    [Fact] public async Task ActionGrantRevisionCannotBeRewritten()
    {
        var (_,action)=await Seed();
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
        await using var command=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET action_grant_revision=action_grant_revision+1 WHERE tenant_id=$1 AND id=$2",c,tx);
        command.Parameters.AddWithValue(tenant);command.Parameters.AddWithValue(action);
        var error=await Assert.ThrowsAsync<PostgresException>(()=>command.ExecuteNonQueryAsync());Assert.Equal("DIRECT_ACTION_GRANT_SNAPSHOT_IMMUTABLE",error.MessageText);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task MissingOrInactiveGrantRejectsIntentAndBusiness(bool inactive)
    {
        var (connection,_)=await Seed(grant:false,enqueue:false);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        if(inactive) {await using var setup=await c.BeginTransactionAsync();await Tenant(c,setup,tenant);await Grant(c,setup,tenant,connection,false);await setup.CommitAsync();}
        var contact=Guid.NewGuid();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
        await using(var business=new NpgsqlCommand("INSERT INTO crm.contacts(tenant_id,id,display_name) VALUES($1,$2,'fixture')",c,tx)) {business.Parameters.AddWithValue(tenant);business.Parameters.AddWithValue(contact);await business.ExecuteNonQueryAsync();}
        await using var command=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",c,tx);
        foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),Guid.NewGuid(),new byte[32]})command.Parameters.AddWithValue(v);
        var error=await Assert.ThrowsAsync<PostgresException>(()=>command.ExecuteScalarAsync());Assert.Equal("DIRECT_ACTION_GRANT_REQUIRED",error.MessageText);
        await tx.RollbackAsync();Assert.Equal(0,await Count("crm.contacts",tenant));Assert.Equal(0,await Count("integration.direct_action_outbox",tenant));
    }
    [Fact] public async Task ConcurrentRevocationPreventsIntentAndBusiness()
    {
        var (connection,_)=await Seed(enqueue:false);
        await using var revoke=new NpgsqlConnection(db.MigrationConnectionString);await revoke.OpenAsync();await using var revokeTx=await revoke.BeginTransactionAsync();await Tenant(revoke,revokeTx,tenant);await Grant(revoke,revokeTx,tenant,connection,false);
        await using var producer=new NpgsqlConnection(db.MigrationConnectionString);await producer.OpenAsync();await using var tx=await producer.BeginTransactionAsync();await Tenant(producer,tx,tenant);
        await using(var business=new NpgsqlCommand("INSERT INTO crm.contacts(tenant_id,id,display_name) VALUES($1,$2,'fixture')",producer,tx)) {business.Parameters.AddWithValue(tenant);business.Parameters.AddWithValue(Guid.NewGuid());await business.ExecuteNonQueryAsync();}
        await using var command=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",producer,tx);
        foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),Guid.NewGuid(),new byte[32]})command.Parameters.AddWithValue(v);
        var pending=command.ExecuteScalarAsync();await using var observer=new NpgsqlConnection(db.AdminConnectionString);await observer.OpenAsync();
        var deadline=DateTime.UtcNow.AddSeconds(20);bool blocked=false;
        while(DateTime.UtcNow<deadline) {await using var q=new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE wait_event_type='Lock' AND $1=ANY(pg_blocking_pids(pid)))",observer);q.Parameters.AddWithValue(revoke.ProcessID);if((await q.ExecuteScalarAsync()) is true){blocked=true;break;}Assert.False(pending.IsCompleted);await Task.Delay(20);}
        Assert.True(blocked);await revokeTx.CommitAsync();var error=await Assert.ThrowsAsync<PostgresException>(async()=>await pending);Assert.Equal("DIRECT_ACTION_GRANT_REQUIRED",error.MessageText);
        await tx.RollbackAsync();Assert.Equal(0,await Count("crm.contacts",tenant));Assert.Equal(0,await Count("integration.direct_action_outbox",tenant));
    }
    [Fact] public async Task LockedFirstConnectionDoesNotStarveOtherConnection()
    {
        var first=await Seed();var second=await Seed();
        await using var holder=new NpgsqlConnection(db.MigrationConnectionString);await holder.OpenAsync();await using var tx=await holder.BeginTransactionAsync();await Tenant(holder,tx,tenant);
        await using var compare=new NpgsqlCommand("SELECT $1::uuid < $2::uuid",holder,tx);compare.Parameters.AddWithValue(first.connection);compare.Parameters.AddWithValue(second.connection);var firstIsLowest=(bool)(await compare.ExecuteScalarAsync())!;
        var locked=firstIsLowest?first:second;var expected=firstIsLowest?second:first;
        await using(var row=new NpgsqlCommand("SELECT 1 FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2 FOR UPDATE",holder,tx)){row.Parameters.AddWithValue(tenant);row.Parameters.AddWithValue(locked.action);await row.ExecuteScalarAsync();}
        await using var source=NpgsqlDataSource.Create(WorkerConnectionString);var dispatcher=new DirectActionDispatcher(source);
        var claimed=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(30),default);
        Assert.NotNull(claimed);Assert.Equal(expected.action,claimed.ActionId);await tx.RollbackAsync();
    }

    [Fact] public async Task MissingGrantReturnsSafeReasonAndAbortsBusinessTransaction()
    {
        var (connection,_)=await Seed(grant:false,enqueue:false);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
        await using(var business=new NpgsqlCommand("INSERT INTO crm.contacts(tenant_id,id,display_name) VALUES($1,$2,'fixture')",c,tx)) {business.Parameters.AddWithValue(tenant);business.Parameters.AddWithValue(Guid.NewGuid());await business.ExecuteNonQueryAsync();}
        var intent=new DirectActionIntent(tenant,connection,1,1,Guid.NewGuid(),Guid.NewGuid(),null,null,new byte[32],"vault:v1:c3ludGhldGlj");
        var result=await new DirectActionOutbox(null!).EnqueueAsync(c,tx,intent,default);
        Assert.Equal("inactive",result.Status);Assert.Equal("ACTION_GRANT_REQUIRED",result.Reason);Assert.NotEqual(Guid.Empty,result.CorrelationId);
        await using(var check=new NpgsqlCommand("SELECT 1",c,tx)) {var error=await Assert.ThrowsAsync<PostgresException>(()=>check.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction,error.SqlState);}
        await tx.RollbackAsync();Assert.Equal(0,await Count("crm.contacts",tenant));Assert.Equal(0,await Count("integration.direct_action_outbox",tenant));
    }

    [Fact] public async Task UpgradePreservesPreviouslyUngrantableWorkWithoutReauthorizing()
    {
        var legacyDb=new PostgresFixture(durableCommits:true);await legacyDb.InitializeAsync();
        try
        {
            var legacyTenant=Guid.NewGuid();var connection=Guid.NewGuid();var action=Guid.NewGuid();
            var legacyWorker="legacy_action_worker_"+Guid.NewGuid().ToString("N");var legacyPassword=Guid.NewGuid().ToString("N");
            await using(var admin=new NpgsqlConnection(legacyDb.AdminConnectionString))
            {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {PostgresFixture.Quote(legacyWorker)} LOGIN PASSWORD '{legacyPassword}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(legacyDb.DatabaseName)} TO {PostgresFixture.Quote(legacyWorker)}");}
            await using var owner=new NpgsqlConnection(legacyDb.MigrationConnectionString);await owner.OpenAsync();
            await using var ctx=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
            var migrator=ctx.GetService<IMigrator>();await migrator.MigrateAsync("20261201087300_DirectActionAuthority");
            await using(var tx=await owner.BeginTransactionAsync())
            {
                await using(var create=new NpgsqlCommand("INSERT INTO platform.tenants VALUES($1,'legacy','active',now())",owner,tx)){create.Parameters.AddWithValue(legacyTenant);await create.ExecuteNonQueryAsync();}
                await Tenant(owner,tx,legacyTenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'legacy','https://example.test','active')","INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/receive','/email','{}','{}')","INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
                {await using var cmd=new NpgsqlCommand(sql,owner,tx);cmd.Parameters.AddWithValue(legacyTenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
                await Authorize(owner,tx,legacyTenant,legacyWorker);
                await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",owner,tx))
                {foreach(var value in new object[]{legacyTenant,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(value);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
                await tx.CommitAsync();
            }
            await migrator.MigrateAsync();
            await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(legacyWorker)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(legacyWorker)}");
            await using(var tx=await owner.BeginTransactionAsync()) {await Tenant(owner,tx,legacyTenant);await Grant(owner,tx,legacyTenant,connection,true);await tx.CommitAsync();}
            var workerCs=new NpgsqlConnectionStringBuilder(legacyDb.AdminConnectionString){Username=legacyWorker,Password=legacyPassword}.ConnectionString;
            await using var source=NpgsqlDataSource.Create(workerCs);var dispatcher=new DirectActionDispatcher(source);
            Assert.Null(await dispatcher.ClaimAsync(legacyTenant,"fixture",TimeSpan.FromSeconds(30),default));
            await using var check=await owner.BeginTransactionAsync();await Tenant(owner,check,legacyTenant);
            await using var count=new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2",owner,check);count.Parameters.AddWithValue(legacyTenant);count.Parameters.AddWithValue(action);Assert.Equal(1L,await count.ExecuteScalarAsync());
        }
        finally {await legacyDb.DisposeAsync();}
    }

}
