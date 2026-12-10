using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class DirectConnectionRetirementRaceTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Admission_and_retirement_fence_in_both_orders(bool admissionFirst)
    {
        var (id, credential, inbox) = (await NewConnection(), Guid.NewGuid(), Guid.NewGuid());
        await using var a = await Open(); await using var b = await Open(); await using var observer = await Open();
        await using (var setup = await a.BeginTransactionAsync())
        {
            await Tenant(a, setup);
            await Exec(a,setup,"UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2",tenant,id);
            await Exec(a,setup,"INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,$4,$5,'owner','inbound-hmac',$6,1,'published')",tenant,id,credential,Guid.NewGuid(),Issuer,new byte[32]);
            await Exec(a,setup,"INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,'race','active')",tenant,id,credential);
            await Exec(a,setup,"INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema) VALUES($1,$2,1,'urn:test','test','/email','{\"type\":\"object\"}'::jsonb)",tenant,id);
            await Exec(a,setup,"INSERT INTO integration.direct_event_subscriptions(tenant_id,connection_id,schema_version,workflow_id,workflow_version) VALUES($1,$2,1,$3,1)",tenant,id,Guid.NewGuid());
            await setup.CommitAsync();
        }
        await using var first=await a.BeginTransactionAsync(); await using var second=await b.BeginTransactionAsync();
        await Tenant(a,first);await Tenant(b,second);
        const string admit="SELECT status FROM integration.admit_direct_inbox($1,$2,$3,1,$4,$5,$6,1,'vault:v1:synthetic')";
        const string retire="SELECT status FROM platform.retire_direct_connection($1,$2,1,$3,'owner','race')";
        object[] args=[tenant,id,credential,inbox,new byte[32],new byte[32]];
        if(admissionFirst)
        {
            Assert.Equal("accepted",await Exec(a,first,admit,args));
            var waiting=Exec(b,second,retire,tenant,id,Issuer);await WaitForLock(observer,b.ProcessID);
            await first.CommitAsync();Assert.Equal("work_pending",await waiting);await second.CommitAsync();
        }
        else
        {
            Assert.Equal("retired",await Exec(a,first,retire,tenant,id,Issuer));
            var waiting=Exec(b,second,admit,args);await WaitForLock(observer,b.ProcessID);
            await first.CommitAsync();Assert.Equal("inactive",await waiting);await second.CommitAsync();
        }
        await using var verify=await observer.BeginTransactionAsync();await Tenant(observer,verify);
        Assert.Equal(admissionFirst?1L:0L,await Exec(observer,verify,"SELECT count(*) FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2",tenant,inbox));
        Assert.Equal(admissionFirst?1L:0L,await Exec(observer,verify,"SELECT count(*) FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2 AND state='pending'",tenant,inbox));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Claim_and_retirement_preserve_existing_work_in_both_orders(bool claimFirst)
    {
        var (id,inbox,flow)=(await NewConnection(),Guid.NewGuid(),Guid.NewGuid());
        await using var a=await Open();await using var b=await Open();await using var observer=await Open();
        await using(var setup=await a.BeginTransactionAsync())
        {
            await Tenant(a,setup);await Exec(a,setup,"UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2",tenant,id);
            await Exec(a,setup,"INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1)",tenant,inbox,id,new byte[32],new byte[32]);
            await Exec(a,setup,"INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)",tenant,inbox,flow);await setup.CommitAsync();
        }
        await using var first=await a.BeginTransactionAsync();await using var second=await b.BeginTransactionAsync();await Tenant(a,first);await Tenant(b,second);
        const string claim="SELECT lease_token FROM integration.claim_direct_event_work($1,'race-worker',30)";
        const string retire="SELECT status FROM platform.retire_direct_connection($1,$2,1,$3,'owner','race')";
        if(claimFirst)
        {
            Assert.IsType<Guid>(await Exec(a,first,claim,tenant));var waiting=Exec(b,second,retire,tenant,id,Issuer);
            await WaitForLock(observer,b.ProcessID);await first.CommitAsync();Assert.Equal("work_pending",await waiting);await second.CommitAsync();
        }
        else
        {
            Assert.Equal("work_pending",await Exec(a,first,retire,tenant,id,Issuer));
            Assert.Null(await Exec(b,second,claim,tenant)); // SKIP LOCKED; no work is stolen while retirement holds the fence.
            await first.CommitAsync();Assert.IsType<Guid>(await Exec(b,second,claim,tenant));await second.CommitAsync();
        }
        await using var verify=await observer.BeginTransactionAsync();await Tenant(observer,verify);
        Assert.Equal(1L,await Exec(observer,verify,"SELECT count(*) FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2 AND state='leased'",tenant,inbox));
        Assert.Equal(1L,await Exec(observer,verify,"SELECT count(*) FROM integration.direct_connections WHERE tenant_id=$1 AND id=$2 AND retired_at IS NULL",tenant,id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publication_and_retirement_serialize_in_both_orders(bool publishFirst)
    {
        var (id,op,fence)=(await NewConnection(),Guid.NewGuid(),Guid.NewGuid());
        await using var a=await Open();await using var b=await Open();await using var observer=await Open();
        await using(var setup=await a.BeginTransactionAsync())
        {
            await Tenant(a,setup);
            await Exec(a,setup,"INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state,lease_fence,lease_until) VALUES($1,$2,$3,$4,$5,'owner','inbound-hmac',$6,1,'reserved',$7,clock_timestamp()+interval '1 minute')",tenant,id,op,Guid.NewGuid(),Issuer,new byte[32],fence);
            await setup.CommitAsync();
        }
        await using var first=await a.BeginTransactionAsync();await using var second=await b.BeginTransactionAsync();await Tenant(a,first);await Tenant(b,second);
        const string publish="SELECT platform.publish_direct_credential($1,$2,$3,$4,'owner',$5,$6)";
        const string retire="SELECT status FROM platform.retire_direct_connection($1,$2,$3,$4,'owner','race')";
        if(publishFirst)
        {
            Assert.Equal("published",await Exec(a,first,publish,tenant,id,op,Issuer,fence,Guid.NewGuid().ToString()));
            var waiting=Exec(b,second,retire,tenant,id,2L,Issuer);await WaitForLock(observer,b.ProcessID);
            await first.CommitAsync();Assert.Equal("retired",await waiting);await second.CommitAsync();
        }
        else
        {
            Assert.Equal("cleanup_pending",await Exec(a,first,retire,tenant,id,1L,Issuer));
            var waiting=Exec(b,second,publish,tenant,id,op,Issuer,fence,Guid.NewGuid().ToString());
            await WaitForLock(observer,b.ProcessID);await first.CommitAsync();Assert.Equal("published",await waiting);await second.CommitAsync();
        }
        await using var verify=await observer.BeginTransactionAsync();await Tenant(observer,verify);
        Assert.Equal(publishFirst?"revoked":"active",await Exec(observer,verify,"SELECT status FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2",tenant,id));
        Assert.Equal(publishFirst?1L:0L,await Exec(observer,verify,"SELECT count(*) FROM integration.direct_connections WHERE tenant_id=$1 AND id=$2 AND retired_at IS NOT NULL",tenant,id));
    }

    private async Task<Guid> NewConnection()
    {
        using var response=await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"Race\",\"baseUrl\":\"https://fixture.example.test\"}",scope:"integrations.install");
        Assert.Equal(HttpStatusCode.Created,response.StatusCode);using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());return json.RootElement.GetProperty("id").GetGuid();
    }
    private async Task<NpgsqlConnection> Open(){var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();return c;}
    private Task<object?> Tenant(NpgsqlConnection c,NpgsqlTransaction tx)=>Exec(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
    private static async Task<object?> Exec(NpgsqlConnection c,NpgsqlTransaction tx,string sql,params object[] values)
    {await using var cmd=new NpgsqlCommand(sql,c,tx);foreach(var v in values)cmd.Parameters.AddWithValue(v);return await cmd.ExecuteScalarAsync();}
    private static async Task WaitForLock(NpgsqlConnection c,int pid)
    {
        var until=DateTime.UtcNow.AddSeconds(10);
        while(DateTime.UtcNow<until){await using var cmd=new NpgsqlCommand("SELECT cardinality(pg_blocking_pids($1)) > 0",c);cmd.Parameters.AddWithValue(pid);if((bool)(await cmd.ExecuteScalarAsync())!)return;await Task.Delay(25);}
        throw new TimeoutException("Expected PostgreSQL lock wait was not observed.");
    }
}
