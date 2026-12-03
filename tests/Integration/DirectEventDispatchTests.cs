using System.Net;
using System.Text.Json;
using Npgsql;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;
using System.Text;
using Xunit;

namespace Integration;

public sealed class DirectEventDispatchTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task Lease_fencing_and_independent_destinations_preserve_work()
    {
        using var response = await Send(HttpMethod.Post, "/api/v1/integrations/connections", "{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}", scope: "integrations.install");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var connection = document.RootElement.GetProperty("id").GetGuid();
        var inbox = Guid.NewGuid(); var first = Guid.NewGuid(); var second = Guid.NewGuid();
        await using var c = new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        await Run(c, tx, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        await Run(c, tx, "UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2", tenant, connection);
        await Run(c, tx, "INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1)", tenant,inbox,connection,new byte[32],new byte[32]);
        await Run(c, tx, "INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1),($1,$2,$4,1)", tenant,inbox,first,second);
        await using var claim = new NpgsqlCommand("SELECT inbox_id,workflow_id,lease_token FROM integration.claim_direct_event_work($1,$2,30)", c,tx);
        claim.Parameters.AddWithValue(tenant);claim.Parameters.AddWithValue("worker-a");
        Guid claimedInbox, workflow, stale;
        await using(var reader=await claim.ExecuteReaderAsync()){Assert.True(await reader.ReadAsync());claimedInbox=reader.GetGuid(0);workflow=reader.GetGuid(1);stale=reader.GetGuid(2);}
        Assert.Equal(inbox,claimedInbox);
        await using(var otherClaim=new NpgsqlCommand("SELECT workflow_id FROM integration.claim_direct_event_work($1,$2,30)",c,tx)){otherClaim.Parameters.AddWithValue(tenant);otherClaim.Parameters.AddWithValue("offline-worker");Assert.NotEqual(workflow,(Guid)(await otherClaim.ExecuteScalarAsync())!);}
        await Run(c,tx,"UPDATE integration.direct_event_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND inbox_id=$2 AND workflow_id=$3",tenant,inbox,workflow);
        await using var reclaim=new NpgsqlCommand("SELECT lease_token FROM integration.claim_direct_event_work($1,$2,30) WHERE workflow_id=$3",c,tx);
        reclaim.Parameters.AddWithValue(tenant);reclaim.Parameters.AddWithValue("worker-b");reclaim.Parameters.AddWithValue(workflow);
        var fresh=(Guid)(await reclaim.ExecuteScalarAsync())!;Assert.NotEqual(stale,fresh);
        Assert.Equal(false,await Run(c,tx,"SELECT integration.complete_direct_event_work($1,$2,$3,1,$4)",tenant,inbox,workflow,stale));
        Assert.Equal(true,await Run(c,tx,"SELECT integration.complete_direct_event_work($1,$2,$3,1,$4)",tenant,inbox,workflow,fresh));
        Assert.Equal(1L,await Run(c,tx,"SELECT count(*) FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2 AND state='leased'",tenant,inbox));
        await Run(c,tx,"UPDATE integration.direct_event_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND inbox_id=$2 AND state='leased'",tenant,inbox);
        await Run(c,tx,"UPDATE integration.direct_connections SET state='disabled' WHERE tenant_id=$1 AND id=$2",tenant,connection);
        Assert.Null(await Run(c,tx,"SELECT inbox_id FROM integration.claim_direct_event_work($1,'worker-c',30)",tenant));
        await Run(c,tx,"UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2",tenant,connection);
        var lastToken=(Guid)(await Run(c,tx,"SELECT lease_token FROM integration.claim_direct_event_work($1,'worker-c',30)",tenant))!;
        var lastWorkflow=workflow==first?second:first;
        Assert.Equal(true,await Run(c,tx,"SELECT integration.complete_direct_event_work($1,$2,$3,1,$4)",tenant,inbox,lastWorkflow,lastToken));
        Assert.Equal(1L,await Run(c,tx,"SELECT count(*) FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2 AND delivery_status='completed' AND terminal_at IS NOT NULL",tenant,inbox));
        await tx.CommitAsync();
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString);await app.OpenAsync();
        await using var denied=new NpgsqlCommand("SELECT * FROM integration.claim_direct_event_work($1,'worker',30)",app);denied.Parameters.AddWithValue(tenant);
        var error=await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteReaderAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);
    }
    [Fact]
    public async Task Offline_and_crash_preserve_work_with_durable_idempotent_test_adapter()
    {
        using var response = await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}",scope:"integrations.install");
        using var document=JsonDocument.Parse(await response.Content.ReadAsStringAsync());var connection=document.RootElement.GetProperty("id").GetGuid();
        var inbox=Guid.NewGuid();var workflow=Guid.NewGuid();
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();
        await using(var tx=await owner.BeginTransactionAsync())
        {
            await Run(owner,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            await Run(owner,tx,"UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2",tenant,connection);
            await Run(owner,tx,"INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1)",tenant,inbox,connection,new byte[32],new byte[32]);
            await Run(owner,tx,"INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)",tenant,inbox,workflow);
            await tx.CommitAsync();
        }
        await using(var create=new NpgsqlCommand("CREATE TABLE integration.test_dispatch_receipt(tenant_id uuid NOT NULL,inbox_id uuid NOT NULL,workflow_id uuid NOT NULL,version integer NOT NULL,PRIMARY KEY(tenant_id,inbox_id,workflow_id,version))",owner)) await create.ExecuteNonQueryAsync();
        await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);
        var dispatch=new DirectEventDispatch(source);var lease=await dispatch.ClaimAsync(tenant,"worker",TimeSpan.FromSeconds(30),default);
        Assert.NotNull(lease);
        Assert.False(await dispatch.CompleteAsync(tenant,inbox,workflow,1,lease!.LeaseToken,null,default));
        await using(var tx=await owner.BeginTransactionAsync())
        {
            await Run(owner,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            Assert.Equal("leased",await Run(owner,tx,"SELECT state FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
            await tx.CommitAsync();
        }
        var receipt=await AdmitTestAdapter(source,tenant,inbox,workflow);
        // Simulate crash after the independent downstream commit and before completion.
        await using(var tx=await owner.BeginTransactionAsync())
        {
            await Run(owner,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            await Run(owner,tx,"UPDATE integration.direct_event_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox);
            await tx.CommitAsync();
        }
        var retry=await dispatch.ClaimAsync(tenant,"worker-retry",TimeSpan.FromSeconds(30),default);Assert.NotNull(retry);
        var retryReceipt=await AdmitTestAdapter(source,tenant,inbox,workflow);Assert.Equal(receipt,retryReceipt);
        Assert.False(await dispatch.CompleteAsync(tenant,inbox,workflow,1,lease.LeaseToken,receipt,default));
        Assert.True(await dispatch.CompleteAsync(tenant,inbox,workflow,1,retry!.LeaseToken,retryReceipt,default));
        await using var count=new NpgsqlCommand("SELECT count(*) FROM integration.test_dispatch_receipt",owner);Assert.Equal(1L,await count.ExecuteScalarAsync());
    }
    [Fact]
    public async Task Retention_respects_hold_open_work_and_thirty_day_boundary()
    {
        using var response=await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}",scope:"integrations.install");
        using var document=JsonDocument.Parse(await response.Content.ReadAsStringAsync());var connection=document.RootElement.GetProperty("id").GetGuid();
        var old=Guid.NewGuid();var held=Guid.NewGuid();var open=Guid.NewGuid();var recent=Guid.NewGuid();
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();
        await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        int n=0;
        foreach(var id in new[]{old,held,open,recent})
        {
            var digest=Enumerable.Repeat((byte)++n,32).ToArray();
            await Run(c,tx,"INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision,delivery_status,terminal_at,legal_hold) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1,'completed',clock_timestamp()-make_interval(days=>$6),$7)",tenant,id,connection,digest,new byte[32],id==recent?29:31,id==held);
        }
        await Run(c,tx,"UPDATE integration.direct_event_projection_work SET state='attached' WHERE tenant_id=$1",tenant);
        await Run(c,tx,"INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)",tenant,open,Guid.NewGuid());
        Assert.Equal(1,await Run(c,tx,"SELECT integration.purge_direct_event_payloads($1,100)",tenant));
        Assert.Equal(1L,await Run(c,tx,"SELECT count(*) FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2 AND ciphertext IS NULL AND octet_length(identity_digest)=32",tenant,old));
        Assert.Equal(3L,await Run(c,tx,"SELECT count(*) FROM integration.direct_event_inbox WHERE tenant_id=$1 AND ciphertext IS NOT NULL",tenant));
        await tx.CommitAsync();
    }
    [Fact]
    public async Task Retention_rejects_stale_repeatable_read_snapshot_before_work_insert()
    {
        using var response=await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}",scope:"integrations.install");
        using var document=JsonDocument.Parse(await response.Content.ReadAsStringAsync());var connection=document.RootElement.GetProperty("id").GetGuid();var inbox=Guid.NewGuid();
        await using var first=new NpgsqlConnection(db.MigrationConnectionString);await first.OpenAsync();
        await using(var setup=await first.BeginTransactionAsync())
        {
            await Run(first,setup,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            await Run(first,setup,"INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision,delivery_status,terminal_at) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1,'completed',clock_timestamp()-interval '31 days')",tenant,inbox,connection,new byte[32],new byte[32]);
            await setup.CommitAsync();
        }
        await using var stale=await first.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        await Run(first,stale,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        Assert.Equal(0L,await Run(first,stale,"SELECT count(*) FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
        await using(var second=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await second.OpenAsync();await using var work=await second.BeginTransactionAsync();
            await Run(second,work,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            await Run(second,work,"INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)",tenant,inbox,Guid.NewGuid());
            await work.CommitAsync();
        }
        var error=await Assert.ThrowsAsync<PostgresException>(()=>Run(first,stale,"SELECT integration.purge_direct_event_payloads($1,100)",tenant));
        Assert.Equal("DIRECT_RETENTION_ISOLATION_INVALID",error.MessageText);
        await stale.RollbackAsync();
        await using var verify=await first.BeginTransactionAsync();await Run(first,verify,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        Assert.Equal(1L,await Run(first,verify,"SELECT count(*) FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2 AND ciphertext IS NOT NULL",tenant,inbox));
    }
    [Fact]
    public async Task Completion_rejects_stale_repeatable_read_snapshot_before_other_completion()
    {
        using var response=await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}",scope:"integrations.install");
        using var document=JsonDocument.Parse(await response.Content.ReadAsStringAsync());var connection=document.RootElement.GetProperty("id").GetGuid();var inbox=Guid.NewGuid();
        var a=Guid.NewGuid();var b=Guid.NewGuid();var tokenA=Guid.NewGuid();var tokenB=Guid.NewGuid();
        await using var first=new NpgsqlConnection(db.MigrationConnectionString);await first.OpenAsync();
        await using(var setup=await first.BeginTransactionAsync())
        {
            await Run(first,setup,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            await Run(first,setup,"INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1)",tenant,inbox,connection,new byte[32],new byte[32]);
            await Run(first,setup,"INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version,state,lease_token,lease_worker,lease_until) VALUES($1,$2,$3,1,'leased',$4,'test',clock_timestamp()+interval '1 minute'),($1,$2,$5,1,'leased',$6,'test',clock_timestamp()+interval '1 minute')",tenant,inbox,a,tokenA,b,tokenB);
            await setup.CommitAsync();
        }
        await using var stale=await first.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        await Run(first,stale,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        Assert.Equal(2L,await Run(first,stale,"SELECT count(*) FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2 AND state='leased'",tenant,inbox));
        await using(var second=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await second.OpenAsync();await using var completion=await second.BeginTransactionAsync();
            await Run(second,completion,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            Assert.Equal(true,await Run(second,completion,"SELECT integration.complete_direct_event_work($1,$2,$3,1,$4)",tenant,inbox,b,tokenB));
            await completion.CommitAsync();
        }
        var error=await Assert.ThrowsAsync<PostgresException>(()=>Run(first,stale,"SELECT integration.complete_direct_event_work($1,$2,$3,1,$4)",tenant,inbox,a,tokenA));
        Assert.Equal("DIRECT_DISPATCH_ISOLATION_INVALID",error.MessageText);
        await stale.RollbackAsync();
        await using var retry=await first.BeginTransactionAsync();await Run(first,retry,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        Assert.Equal(true,await Run(first,retry,"SELECT integration.complete_direct_event_work($1,$2,$3,1,$4)",tenant,inbox,a,tokenA));
        Assert.Equal(1L,await Run(first,retry,"SELECT count(*) FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2 AND delivery_status='completed' AND terminal_at IS NOT NULL",tenant,inbox));
        await retry.CommitAsync();
    }
    [Fact]
    public async Task Retention_and_work_insert_serialize_in_both_orders()
    {
        using var response=await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}",scope:"integrations.install");
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());var connection=json.RootElement.GetProperty("id").GetGuid();var one=Guid.NewGuid();var two=Guid.NewGuid();
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        await using(var setup=await c.BeginTransactionAsync())
        {
            await Run(c,setup,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            foreach(var pair in new[]{(one,(byte)1),(two,(byte)2)}) await Run(c,setup,"INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision,delivery_status,terminal_at) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1,'completed',clock_timestamp()-interval '31 days')",tenant,pair.Item1,connection,Enumerable.Repeat(pair.Item2,32).ToArray(),new byte[32]);
            await Run(c,setup,"UPDATE integration.direct_event_projection_work SET state='attached' WHERE tenant_id=$1",tenant);
            await setup.CommitAsync();
        }
        await using var worker=new NpgsqlConnection(db.MigrationConnectionString);await worker.OpenAsync();
        await using(var insertion=await worker.BeginTransactionAsync())
        {
            await Run(worker,insertion,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            await Run(worker,insertion,"INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)",tenant,one,Guid.NewGuid());
            await using var purge=await c.BeginTransactionAsync();await Run(c,purge,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            Assert.Equal(1,await Run(c,purge,"SELECT integration.purge_direct_event_payloads($1,100)",tenant));
            await using var late=new NpgsqlConnection(db.MigrationConnectionString);await late.OpenAsync();await using var lateTx=await late.BeginTransactionAsync();
            await Run(late,lateTx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            var pending=Run(late,lateTx,"INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)",tenant,two,Guid.NewGuid());
            var deadline=DateTime.UtcNow.AddSeconds(10);bool blocked=false;
            while(DateTime.UtcNow<deadline){await using var q=new NpgsqlCommand("SELECT wait_event_type='Lock' FROM pg_stat_activity WHERE pid=$1",c,purge);q.Parameters.AddWithValue(late.ProcessID);blocked=(await q.ExecuteScalarAsync()) is true;if(blocked)break;Assert.False(pending.IsCompleted);await Task.Delay(20);}
            Assert.True(blocked);await purge.CommitAsync();await insertion.CommitAsync();
            var blockedError=await Assert.ThrowsAsync<PostgresException>(()=>pending);Assert.Equal("EVENT_PAYLOAD_EXPIRED",blockedError.MessageText);
            await lateTx.RollbackAsync();
        }
        await using(var check=await c.BeginTransactionAsync())
        {
            await Run(c,check,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            Assert.Equal(1L,await Run(c,check,"SELECT count(*) FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2 AND ciphertext IS NOT NULL",tenant,one));
            var error=await Assert.ThrowsAsync<PostgresException>(()=>Run(c,check,"INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)",tenant,two,Guid.NewGuid()));
            Assert.Equal("EVENT_PAYLOAD_EXPIRED",error.MessageText);
        }
    }
    [Fact]
    public async Task Concurrent_completions_under_read_committed_set_terminal_once()
    {
        using var response=await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}",scope:"integrations.install");
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());var connection=json.RootElement.GetProperty("id").GetGuid();var inbox=Guid.NewGuid();var one=Guid.NewGuid();var two=Guid.NewGuid();var a=Guid.NewGuid();var b=Guid.NewGuid();
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        await using(var setup=await c.BeginTransactionAsync())
        {
            await Run(c,setup,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            await Run(c,setup,"INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1)",tenant,inbox,connection,new byte[32],new byte[32]);
            await Run(c,setup,"INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version,state,lease_token,lease_worker,lease_until) VALUES($1,$2,$3,1,'leased',$4,'test',clock_timestamp()+interval '1 minute'),($1,$2,$5,1,'leased',$6,'test',clock_timestamp()+interval '1 minute')",tenant,inbox,one,a,two,b);
            await setup.CommitAsync();
        }
        await using var first=await c.BeginTransactionAsync();await Run(c,first,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        Assert.Equal(true,await Run(c,first,"SELECT integration.complete_direct_event_work($1,$2,$3,1,$4)",tenant,inbox,one,a));
        await using var other=new NpgsqlConnection(db.MigrationConnectionString);await other.OpenAsync();await using var second=await other.BeginTransactionAsync();
        await Run(other,second,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        var pending=Run(other,second,"SELECT integration.complete_direct_event_work($1,$2,$3,1,$4)",tenant,inbox,two,b);
        await using var observer=new NpgsqlConnection(db.MigrationConnectionString);await observer.OpenAsync();var deadline=DateTime.UtcNow.AddSeconds(10);bool blocked=false;
        while(DateTime.UtcNow<deadline){await using var q=new NpgsqlCommand("SELECT wait_event_type='Lock' FROM pg_stat_activity WHERE pid=$1",observer);q.Parameters.AddWithValue(other.ProcessID);blocked=(await q.ExecuteScalarAsync()) is true;if(blocked)break;Assert.False(pending.IsCompleted);await Task.Delay(20);}
        Assert.True(blocked);await first.CommitAsync();Assert.Equal(true,await pending.WaitAsync(TimeSpan.FromSeconds(10)));await second.CommitAsync();
        await using var verify=await c.BeginTransactionAsync();await Run(c,verify,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        Assert.Equal(1L,await Run(c,verify,"SELECT count(*) FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2 AND delivery_status='completed' AND terminal_at IS NOT NULL",tenant,inbox));
    }
    [Fact]
    public async Task Processor_requires_adapter_and_durable_receipt_before_completing()
    {
        using var response=await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}",scope:"integrations.install");
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());var connection=json.RootElement.GetProperty("id").GetGuid();var inbox=Guid.NewGuid();var flow=Guid.NewGuid();
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        await using(var setup=await c.BeginTransactionAsync())
        {
            await Run(c,setup,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            await Run(c,setup,"UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2",tenant,connection);
            await Run(c,setup,"INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1)",tenant,inbox,connection,new byte[32],new byte[32]);
            await Run(c,setup,"INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)",tenant,inbox,flow);await setup.CommitAsync();
        }
        await using(var create=new NpgsqlCommand("CREATE TABLE integration.test_dispatch_receipt(tenant_id uuid NOT NULL,inbox_id uuid NOT NULL,workflow_id uuid NOT NULL,version integer NOT NULL,PRIMARY KEY(tenant_id,inbox_id,workflow_id,version))",c))await create.ExecuteNonQueryAsync();
        await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);var dispatch=new DirectEventDispatch(source);
        var synthetic=Encoding.UTF8.GetBytes("synthetic event");int decrypts=0;
        Task<DirectInboxTransitResult> Decrypt(Guid t,Guid conn,Guid id,string cipher,CancellationToken ct)
        {Assert.Equal(tenant,t);Assert.Equal(connection,conn);Assert.Equal(inbox,id);Assert.Equal("vault:v1:synthetic",cipher);decrypts++;return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Plaintext:synthetic.ToArray()));}
        var missing=new DirectEventTriggerProcessor(dispatch,Decrypt,null);
        var noAdapter=await missing.ProcessAsync(tenant,"test-worker",TimeSpan.FromSeconds(30),default);
        Assert.Equal("TRIGGER_ADAPTER_UNAVAILABLE",noAdapter.Reason);Assert.Equal(0,decrypts);
        await using(var tx=await c.BeginTransactionAsync()){await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());Assert.Equal("pending",await Run(c,tx,"SELECT state FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));}
        var badDecrypt=new DirectEventTriggerProcessor(dispatch,(t,c2,i,body,ct)=>throw new Exception("synthetic event: secret"),new ThrowingAdapter());
        var decryptFailure=await badDecrypt.ProcessAsync(tenant,"test-worker",TimeSpan.FromSeconds(30),default);
        Assert.Equal("TRIGGER_UNAVAILABLE",decryptFailure.Reason);Assert.DoesNotContain("synthetic event",decryptFailure.ToString());
        await using(var tx=await c.BeginTransactionAsync()){await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());await Run(c,tx,"UPDATE integration.direct_event_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox);await tx.CommitAsync();}
        using(var cancelling=new CancellationTokenSource())
        {
            var cancellable=new DirectEventTriggerProcessor(dispatch,Decrypt,new CancellingAdapter(cancelling));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>cancellable.ProcessAsync(tenant,"test-worker",TimeSpan.FromSeconds(30),cancelling.Token));
        }
        await using(var tx=await c.BeginTransactionAsync()){await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());await Run(c,tx,"UPDATE integration.direct_event_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox);await tx.CommitAsync();}
        var throwing=new DirectEventTriggerProcessor(dispatch,Decrypt,new ThrowingAdapter());
        var failure=await throwing.ProcessAsync(tenant,"test-worker",TimeSpan.FromSeconds(30),default);
        Assert.False(failure.Success);Assert.Equal("TRIGGER_UNAVAILABLE",failure.Reason);Assert.NotEqual(Guid.Empty,failure.CorrelationId);Assert.DoesNotContain("synthetic event",failure.ToString());
        await using(var tx=await c.BeginTransactionAsync()){await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());await Run(c,tx,"UPDATE integration.direct_event_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox);await tx.CommitAsync();}
        using(var cancelled=new CancellationTokenSource()){cancelled.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>throwing.ProcessAsync(tenant,"test-worker",TimeSpan.FromSeconds(30),cancelled.Token));}
        var adapter=new DurableAdapter(source,synthetic);var processor=new DirectEventTriggerProcessor(dispatch,Decrypt,adapter);
        var result=await processor.ProcessAsync(tenant,"test-worker",TimeSpan.FromSeconds(30),default);
        Assert.True(result.Success);Assert.Equal("OK",result.Reason);Assert.NotEqual(Guid.Empty,result.CorrelationId);Assert.Equal(3,decrypts);
        await using(var tx=await c.BeginTransactionAsync()){await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());Assert.Equal("completed",await Run(c,tx,"SELECT state FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));}
    }
    // ADR-021: a later workflow must resolve an authorized contact and retain
    // both that contact's ID and version before attempting a conditional update.
    [Fact]
    public async Task Raw_trigger_does_not_bind_reused_email_to_a_contact()
    {
        var original=await CreateId("/api/v1/contacts","{\"displayName\":\"Original\",\"email\":\"reuse@example.test\"}");
        using(var move=await Send(HttpMethod.Patch,$"/api/v1/contacts/{original}","{\"email\":\"moved@example.test\"}",match:new[]{"\"v1\""}))
            Assert.Equal(HttpStatusCode.OK,move.StatusCode);
        var replacement=await CreateId("/api/v1/contacts","{\"displayName\":\"Replacement\",\"email\":\"reuse@example.test\"}");
        Assert.NotEqual(original,replacement);
        var beforeContacts=await Count("crm.contacts",tenant);
        var beforeEvents=await Count("outbox.events",tenant);
        using var response=await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}",scope:"integrations.install");
        Assert.Equal(HttpStatusCode.Created,response.StatusCode);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var connection=json.RootElement.GetProperty("id").GetGuid();var inbox=Guid.NewGuid();var flow=Guid.NewGuid();
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();
        await using(var setup=await owner.BeginTransactionAsync())
        {
            await Run(owner,setup,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            await Run(owner,setup,"UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2",tenant,connection);
            await Run(owner,setup,"INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1)",tenant,inbox,connection,new byte[32],new byte[32]);
            await Run(owner,setup,"INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)",tenant,inbox,flow);
            await setup.CommitAsync();
        }
        await using(var create=new NpgsqlCommand("CREATE TABLE integration.test_dispatch_receipt(tenant_id uuid NOT NULL,inbox_id uuid NOT NULL,workflow_id uuid NOT NULL,version integer NOT NULL,PRIMARY KEY(tenant_id,inbox_id,workflow_id,version))",owner))await create.ExecuteNonQueryAsync();
        await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);
        var payload=Encoding.UTF8.GetBytes("{\"specversion\":\"1.0\",\"id\":\"event-1\",\"source\":\"urn:test\",\"type\":\"test\",\"time\":\"2026-12-01T00:00:00Z\",\"data\":{\"email\":\"reuse@example.test\"}}");
        Task<DirectInboxTransitResult> Decrypt(Guid t,Guid c,Guid i,string ciphertext,CancellationToken ct)
        {Assert.Equal((tenant,connection,inbox),(t,c,i));return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Plaintext:payload.ToArray()));}
        var adapter=new RawBoundaryAdapter(source,payload,tenant,inbox,flow);
        var result=await new DirectEventTriggerProcessor(new DirectEventDispatch(source),Decrypt,adapter).ProcessAsync(tenant,"worker",TimeSpan.FromSeconds(30),default);
        Assert.True(result.Success);Assert.True(adapter.Called);
        Assert.Equal(beforeContacts,await Count("crm.contacts",tenant));Assert.Equal(beforeEvents,await Count("outbox.events",tenant));
        using var current=await Send(HttpMethod.Get,$"/api/v1/contacts/{replacement}");
        Assert.Equal(HttpStatusCode.OK,current.StatusCode);Assert.Equal("\"v1\"",current.Headers.ETag!.ToString());
        using var state=JsonDocument.Parse(await current.Content.ReadAsStringAsync());
        Assert.Equal("Replacement",state.RootElement.GetProperty("displayName").GetString());
    }

    private sealed class RawBoundaryAdapter(NpgsqlDataSource source,byte[] expected,Guid tenant,Guid inbox,Guid workflow):IDirectEventTriggerAdapter
    {
        public bool Called { get; private set; }
        public async Task<TriggerReceipt?> AdmitAsync(Guid tenantId,Guid inboxId,Guid workflowId,int version,byte[] payload,CancellationToken ct)
        {
            Assert.Equal((tenant,inbox,workflow,1),(tenantId,inboxId,workflowId,version));
            Assert.Equal(expected,payload);
            using var envelope=JsonDocument.Parse(payload);
            Assert.Equal("reuse@example.test",envelope.RootElement.GetProperty("data").GetProperty("email").GetString());
            Assert.False(envelope.RootElement.GetProperty("data").TryGetProperty("contactId",out _));
            Called=true;
            return await AdmitTestAdapter(source,tenantId,inboxId,workflowId);
        }
    }

    [Fact]
    public async Task Offline_destination_does_not_block_another_destination()
    {
        using var response=await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}",scope:"integrations.install");
        Assert.Equal(HttpStatusCode.Created,response.StatusCode);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());var connection=json.RootElement.GetProperty("id").GetGuid();
        var inbox=Guid.NewGuid();var offline=Guid.Parse("00000000-0000-0000-0000-000000000001");var online=Guid.Parse("00000000-0000-0000-0000-000000000002");
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();
        await using(var setup=await owner.BeginTransactionAsync())
        {
            await Run(owner,setup,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            await Run(owner,setup,"UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2",tenant,connection);
            await Run(owner,setup,"INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1)",tenant,inbox,connection,new byte[32],new byte[32]);
            await Run(owner,setup,"INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1),($1,$2,$4,1)",tenant,inbox,offline,online);
            await setup.CommitAsync();
        }
        await using(var create=new NpgsqlCommand("CREATE TABLE integration.test_dispatch_receipt(tenant_id uuid NOT NULL,inbox_id uuid NOT NULL,workflow_id uuid NOT NULL,version integer NOT NULL,PRIMARY KEY(tenant_id,inbox_id,workflow_id,version))",owner))await create.ExecuteNonQueryAsync();
        await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);
        var dispatch=new DirectEventDispatch(source);
        Task<DirectInboxTransitResult> Decrypt(Guid t,Guid c,Guid i,string cipher,CancellationToken ct)
            => Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Plaintext:Encoding.UTF8.GetBytes("synthetic")));
        var processor=new DirectEventTriggerProcessor(dispatch,Decrypt,new PartlyOfflineAdapter(source,offline));
        var first=await processor.ProcessAsync(tenant,"worker-a",TimeSpan.FromSeconds(30),default);
        Assert.False(first.Success);Assert.Equal("TRIGGER_ADAPTER_UNAVAILABLE",first.Reason);
        var second=await processor.ProcessAsync(tenant,"worker-b",TimeSpan.FromSeconds(30),default);
        Assert.True(second.Success);
        await using var verify=await owner.BeginTransactionAsync();
        await Run(owner,verify,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        Assert.Equal("leased",await Run(owner,verify,"SELECT state FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2 AND workflow_id=$3",tenant,inbox,offline));
        Assert.Equal("completed",await Run(owner,verify,"SELECT state FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2 AND workflow_id=$3",tenant,inbox,online));
        Assert.Equal("pending",await Run(owner,verify,"SELECT delivery_status FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2",tenant,inbox));
    }

    [Fact]
    public async Task Disabled_connection_keeps_dedup_tombstone_after_long_terminal_retention()
    {
        using var response=await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}",scope:"integrations.install");
        Assert.Equal(HttpStatusCode.Created,response.StatusCode);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());var connection=json.RootElement.GetProperty("id").GetGuid();var inbox=Guid.NewGuid();
        var digest=Enumerable.Repeat((byte)7,32).ToArray();var hash=Enumerable.Repeat((byte)9,32).ToArray();
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();
        await Run(owner,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        await Run(owner,tx,"UPDATE integration.direct_connections SET state='disabled' WHERE tenant_id=$1 AND id=$2",tenant,connection);
        await Run(owner,tx,"INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision,delivery_status,terminal_at) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1,'completed',clock_timestamp()-interval '121 days')",tenant,inbox,connection,digest,hash);
        await Run(owner,tx,"UPDATE integration.direct_event_projection_work SET state='attached' WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox);
        Assert.Equal(1,await Run(owner,tx,"SELECT integration.purge_direct_event_payloads($1,100)",tenant));
        Assert.Equal(1L,await Run(owner,tx,"SELECT count(*) FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2 AND connection_id=$3 AND identity_digest=$4 AND body_hash=$5 AND schema_version=1 AND ciphertext IS NULL",tenant,inbox,connection,digest,hash));
    }

    private sealed class PartlyOfflineAdapter(NpgsqlDataSource source,Guid offline):IDirectEventTriggerAdapter
    {
        public async Task<TriggerReceipt?> AdmitAsync(Guid tenantId,Guid inboxId,Guid workflowId,int version,byte[] payload,CancellationToken ct)
        {
            if(workflowId==offline)return null;
            return await AdmitTestAdapter(source,tenantId,inboxId,workflowId);
        }
    }
    private sealed class CancellingAdapter(CancellationTokenSource source):IDirectEventTriggerAdapter
    {
        public Task<TriggerReceipt?> AdmitAsync(Guid tenantId,Guid inboxId,Guid workflowId,int version,byte[] payload,CancellationToken ct)
        {source.Cancel();return Task.FromCanceled<TriggerReceipt?>(ct);}
    }
    private sealed class ThrowingAdapter:IDirectEventTriggerAdapter
    {
        public Task<TriggerReceipt?> AdmitAsync(Guid tenantId,Guid inboxId,Guid workflowId,int version,byte[] payload,CancellationToken ct)
            => throw new HttpRequestException("synthetic event: secret");
    }
    private sealed class DurableAdapter(NpgsqlDataSource source,byte[] expected):IDirectEventTriggerAdapter
    {
        public async Task<TriggerReceipt?> AdmitAsync(Guid tenantId,Guid inboxId,Guid workflowId,int version,byte[] payload,CancellationToken ct)
        {Assert.Equal(expected,payload);return await AdmitTestAdapter(source,tenantId,inboxId,workflowId);}
    }
    private static async Task<TriggerReceipt> AdmitTestAdapter(NpgsqlDataSource source,Guid tenantId,Guid inboxId,Guid workflowId)
    {
        await using var connection=await source.OpenConnectionAsync();
        await using var insert=new NpgsqlCommand("INSERT INTO integration.test_dispatch_receipt(tenant_id,inbox_id,workflow_id,version) VALUES($1,$2,$3,1) ON CONFLICT DO NOTHING",connection);
        insert.Parameters.AddWithValue(tenantId);insert.Parameters.AddWithValue(inboxId);insert.Parameters.AddWithValue(workflowId);
        await insert.ExecuteNonQueryAsync();return new TriggerReceipt(tenantId,inboxId,workflowId,1);
    }
    private static async Task<object?> Run(NpgsqlConnection c,NpgsqlTransaction tx,string sql,params object[] values)
    {await using var command=new NpgsqlCommand(sql,c,tx);foreach(var value in values)command.Parameters.AddWithValue(value);return await command.ExecuteScalarAsync();}
}
