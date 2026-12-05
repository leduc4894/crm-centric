using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Integration.Fixtures;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class DirectEventInboxStoreTests() : DefinitionEndpointFixture(durableCommits:true)
{
    [Fact]
    public async Task Store_validates_encrypts_and_commits_then_duplicate_bypasses_schema_and_encryption()
    {
        var conn=Guid.NewGuid();var credential=Guid.NewGuid();var workflow=Guid.NewGuid();var key=Enumerable.Repeat((byte)23,32).ToArray();
        await Seed(conn,credential,workflow,key);
        await using var owner=NpgsqlDataSource.Create(await Ingress()); await using var app=NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var guard=new DirectInboxDedupGuard(app,_=>Task.FromResult<byte[]?>(key.ToArray()));var calls=0;byte[]? captured=null;Guid capturedInbox=Guid.Empty;
        var store=new DirectEventInboxStore(owner,guard,(t,c,i,b,ct)=>{calls++;captured=b.ToArray();capturedInbox=i;return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v1:c3ludGhldGlj"));});
        var bytes=Encoding.UTF8.GetBytes("{\"specversion\":\"1.0\",\"id\":\"e-1\",\"source\":\"urn:test\",\"type\":\"test\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{\"email\":\"person@example.test\"}}");
        var verified=new DirectVerificationResult(true,200,"OK",Guid.NewGuid(),tenant,conn,credential,1,bytes,"e-1",1);
        Assert.True(DirectEventEnvelope.TryParse(bytes,"e-1",out _),"synthetic envelope should validate");
        Assert.True(DirectEventPayloadValidator.Validate(bytes,"e-1","urn:test","test","/email",Encoding.UTF8.GetBytes("{\"type\":\"object\",\"required\":[\"email\"]}")),"synthetic pinned schema should validate");
        var admitted=await store.AdmitAsync(verified,default);
        Assert.True(admitted.StatusCode==202,$"Unexpected admission status {admitted.StatusCode} reason {admitted.Reason}");Assert.Equal("accepted",admitted.Status);Assert.NotNull(admitted.InboxId);Assert.Equal(admitted.InboxId,capturedInbox);Assert.Equal(bytes,captured);Assert.Equal(1,calls);
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx);
            await using var query=new NpgsqlCommand("SELECT i.ciphertext,i.delivery_status,(SELECT count(*) FROM integration.direct_event_work w WHERE (w.tenant_id,w.inbox_id)=(i.tenant_id,i.id)) FROM integration.direct_event_inbox i WHERE (i.tenant_id,i.id)=($1,$2)",c,tx);
            query.Parameters.AddWithValue(tenant);query.Parameters.AddWithValue(admitted.InboxId!.Value);await using var r=await query.ExecuteReaderAsync();Assert.True(await r.ReadAsync());Assert.Equal("vault:v1:c3ludGhldGlj",r.GetString(0));Assert.DoesNotContain("person",r.GetString(0));Assert.Equal(1L,r.GetInt64(2));
        }
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
        {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx);await using var deactivate=new NpgsqlCommand("UPDATE integration.direct_event_catalog SET active=false WHERE tenant_id=$1 AND connection_id=$2",c,tx);deactivate.Parameters.AddWithValue(tenant);deactivate.Parameters.AddWithValue(conn);await deactivate.ExecuteNonQueryAsync();await tx.CommitAsync();}
        var duplicate=await store.AdmitAsync(verified,default);Assert.Equal(202,duplicate.StatusCode);Assert.Equal("duplicate",duplicate.Status);Assert.Equal(admitted.InboxId,duplicate.InboxId);Assert.Equal(1,calls);
        var modified=new DirectVerificationResult(true,200,"OK",Guid.NewGuid(),tenant,conn,credential,1,Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("person@","changed@")),"e-1",1);
        var conflict=await store.AdmitAsync(modified,default);Assert.Equal(409,conflict.StatusCode);Assert.Equal(1,calls);
    }
    [Fact]
    public async Task Inflight_admission_after_provider_shutdown_returns_safe_unavailable()
    {
        var conn=Guid.NewGuid();var credential=Guid.NewGuid();var key=Enumerable.Repeat((byte)31,32).ToArray();await Seed(conn,credential,Guid.NewGuid(),key);
        await using var ingress=NpgsqlDataSource.Create(await Ingress());await using var app=NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guard=new DirectInboxDedupGuard(app,async ct=>{entered.TrySetResult();await release.Task.WaitAsync(ct);throw new ObjectDisposedException("synthetic-provider");});
        var store=new DirectEventInboxStore(ingress,guard,(t,c,i,b,ct)=>throw new Xunit.Sdk.XunitException("encryption must not occur"));
        var body=Encoding.UTF8.GetBytes("{\"specversion\":\"1.0\",\"id\":\"e-1\",\"source\":\"urn:test\",\"type\":\"test\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{\"email\":\"x\"}}");
        var task=store.AdmitAsync(new DirectVerificationResult(true,200,"OK",Guid.NewGuid(),tenant,conn,credential,1,body,"e-1",1),default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));release.TrySetResult();
        var response=await task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(503,response.StatusCode);Assert.Equal("INGEST_UNAVAILABLE",response.Reason);Assert.NotEqual(Guid.Empty,response.CorrelationId);
        Assert.Equal(0,await Count("integration.direct_event_inbox",tenant));
    }
    [Fact]
    public async Task Store_never_acknowledges_when_schema_or_encryption_fails()
    {
        var conn=Guid.NewGuid();var credential=Guid.NewGuid();var key=Enumerable.Repeat((byte)24,32).ToArray();await Seed(conn,credential,Guid.NewGuid(),key);
        await using var owner=NpgsqlDataSource.Create(await Ingress());await using var app=NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var guard=new DirectInboxDedupGuard(app,_=>Task.FromResult<byte[]?>(key.ToArray()));var calls=0;
        var store=new DirectEventInboxStore(owner,guard,(t,c,i,b,ct)=>{calls++;return Task.FromResult(new DirectInboxTransitResult(false,"PAYLOAD_PROTECTION_UNAVAILABLE",Guid.NewGuid()));});
        var invalid=Encoding.UTF8.GetBytes("{\"specversion\":\"1.0\",\"id\":\"e-1\",\"source\":\"urn:test\",\"type\":\"test\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{}}");
        var request=new DirectVerificationResult(true,200,"OK",Guid.NewGuid(),tenant,conn,credential,1,invalid,"e-1",1);
        var rejected=await store.AdmitAsync(request,default);Assert.Equal(400,rejected.StatusCode);Assert.Equal(0,calls);
        var valid=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(invalid).Replace("\"data\":{}","\"data\":{\"email\":\"x\"}"));
        var unavailable=await store.AdmitAsync(new DirectVerificationResult(true,200,"OK",Guid.NewGuid(),tenant,conn,credential,1,valid,"e-1",1),default);Assert.Equal(503,unavailable.StatusCode);Assert.Equal(1,calls);Assert.Equal(0,await Count("integration.direct_event_inbox",tenant));
    }
    [Fact]
    public async Task Header_body_id_mismatch_is_distinct_before_and_after_a_duplicate_receipt()
    {
        var conn=Guid.NewGuid();var credential=Guid.NewGuid();var key=Enumerable.Repeat((byte)28,32).ToArray();await Seed(conn,credential,Guid.NewGuid(),key);
        await using var ingress=NpgsqlDataSource.Create(await Ingress());await using var app=NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var count=0;var store=new DirectEventInboxStore(ingress,new DirectInboxDedupGuard(app,_=>Task.FromResult<byte[]?>(key.ToArray())),(t,c,i,b,ct)=>{count++;return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v1:c3ludGhldGlj"));});
        var body=Encoding.UTF8.GetBytes("{\"specversion\":\"1.0\",\"id\":\"e-1\",\"source\":\"urn:test\",\"type\":\"test\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{\"email\":\"x\"}}");
        DirectVerificationResult Request(string id)=>new(true,200,"OK",Guid.NewGuid(),tenant,conn,credential,1,body,id,1);
        var invalid=await store.AdmitAsync(Request("e-2"),default);Assert.Equal(400,invalid.StatusCode);Assert.Equal("EVENT_HEADER_ID_MISMATCH",invalid.Reason);Assert.Equal(0,count);
        Assert.Equal(202,(await store.AdmitAsync(Request("e-1"),default)).StatusCode);Assert.Equal(1,count);
        var retry=await store.AdmitAsync(Request("e-2"),default);Assert.Equal(400,retry.StatusCode);Assert.Equal("EVENT_HEADER_ID_MISMATCH",retry.Reason);Assert.Equal(1,count);
    }
    [Theory]
    [InlineData("urn:other","test")]
    [InlineData("urn:test","other")]
    public async Task Authenticated_catalog_source_or_type_mismatch_is_scope_denied(string source,string type)
    {
        var conn=Guid.NewGuid();var credential=Guid.NewGuid();var key=Enumerable.Repeat((byte)29,32).ToArray();await Seed(conn,credential,Guid.NewGuid(),key);
        await using var ingress=NpgsqlDataSource.Create(await Ingress());await using var app=NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var count=0;var store=new DirectEventInboxStore(ingress,new DirectInboxDedupGuard(app,_=>Task.FromResult<byte[]?>(key.ToArray())),(t,c,i,b,ct)=>{count++;return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v1:c3ludGhldGlj"));});
        var body=Encoding.UTF8.GetBytes($"{{\"specversion\":\"1.0\",\"id\":\"e-1\",\"source\":\"{source}\",\"type\":\"{type}\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{{\"email\":\"x\"}}}}");
        var result=await store.AdmitAsync(new DirectVerificationResult(true,200,"OK",Guid.NewGuid(),tenant,conn,credential,1,body,"e-1",1),default);
        Assert.Equal(403,result.StatusCode);Assert.Equal("EVENT_SCOPE_DENIED",result.Reason);Assert.Equal(0,count);Assert.Equal(0,await Count("integration.direct_event_inbox",tenant));
    }
    [Fact]
    public async Task Verified_body_cannot_be_changed_by_caller_before_admission()
    {
        var conn=Guid.NewGuid();var credential=Guid.NewGuid();var key=Enumerable.Repeat((byte)27,32).ToArray();await Seed(conn,credential,Guid.NewGuid(),key);
        await using var ingress=NpgsqlDataSource.Create(await Ingress());await using var app=NpgsqlDataSource.Create(db.ApplicationConnectionString);
        byte[]? encryptedInput=null;
        var store=new DirectEventInboxStore(ingress,new DirectInboxDedupGuard(app,_=>Task.FromResult<byte[]?>(key.ToArray())),(t,c,i,b,ct)=>{encryptedInput=b.ToArray();return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v1:c3ludGhldGlj"));});
        var body=Encoding.UTF8.GetBytes("{\"specversion\":\"1.0\",\"id\":\"e-1\",\"source\":\"urn:test\",\"type\":\"test\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{\"email\":\"x\"}}");
        var original=body.ToArray();var timestamp=1700000000L;
        var frame=Encoding.UTF8.GetBytes($"crm-direct-webhook-v1\nPOST\n/api/v1/integrations/direct-events\n{conn:D}\nkey_1\n{timestamp}\ne-1\n1\n");
        var signature="v1="+Convert.ToHexStringLower(HMACSHA256.HashData(key,frame.Concat(body).ToArray()));
        var headers=new Dictionary<string,string[]> { ["X-Connection-Id"]=[conn.ToString("D")], ["X-Webhook-Key-Id"]=["key_1"], ["X-Event-Timestamp"]=[timestamp.ToString()], ["X-Event-Id"]=["e-1"], ["X-Event-Schema-Version"]=["1"], ["X-Event-Signature"]=[signature] };
        var verifier=new DirectEventVerifier(new SyntheticBinding(tenant,conn,credential,key),new DirectEventRateLimiter(2,TimeSpan.FromMinutes(1)));
        var verified=await verifier.VerifyAsync(new DirectRequest("POST","/api/v1/integrations/direct-events","application/cloudevents+json",null,headers,body,timestamp),default);
        Assert.True(verified.Success);body[0]=0;
        var exposed=Assert.IsType<byte[]>(verified.Body);exposed[0]=0;
        var accepted=await store.AdmitAsync(verified,default);
        Assert.Equal(202,accepted.StatusCode);Assert.Equal(original,encryptedInput);
    }
    private sealed class SyntheticBinding(Guid tenant,Guid connection,Guid credential,byte[] key):IDirectEventBindingResolver
    {
        public Task<DirectBindingResult> ResolveAsync(Guid c,string id,CancellationToken ct)
            =>Task.FromResult(new DirectBindingResult(DirectBindingStatus.Found,tenant,connection,credential,1,key));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disable_or_credential_revocation_between_probe_and_commit_never_acknowledges(bool revoke)
    {
        var conn=Guid.NewGuid();var credential=Guid.NewGuid();var key=Enumerable.Repeat((byte)25,32).ToArray();await Seed(conn,credential,Guid.NewGuid(),key);
        await using var ingress=NpgsqlDataSource.Create(await Ingress());await using var app=NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var guard=new DirectInboxDedupGuard(app,_=>Task.FromResult<byte[]?>(key.ToArray()));
        var store=new DirectEventInboxStore(ingress,guard,async (t,c,i,b,ct)=>
        {
            await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync(ct);await using var tx=await owner.BeginTransactionAsync(ct);await Tenant(owner,tx);
            var sql=revoke?"UPDATE integration.direct_credential_bindings SET status='revoked' WHERE tenant_id=$1 AND connection_id=$2 AND slot='inbound-hmac'":"UPDATE integration.direct_connections SET state='disabled' WHERE tenant_id=$1 AND id=$2";
            await using var change=new NpgsqlCommand(sql,owner,tx);change.Parameters.AddWithValue(tenant);change.Parameters.AddWithValue(conn);await change.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);
            return new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v1:c3ludGhldGlj");
        });
        var body=Encoding.UTF8.GetBytes("{\"specversion\":\"1.0\",\"id\":\"e-1\",\"source\":\"urn:test\",\"type\":\"test\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{\"email\":\"x\"}}");
        var result=await store.AdmitAsync(new DirectVerificationResult(true,200,"OK",Guid.NewGuid(),tenant,conn,credential,1,body,"e-1",1),default);
        Assert.Equal(403,result.StatusCode);Assert.Equal("CONNECTION_INACTIVE",result.Reason);Assert.Equal(0,await Count("integration.direct_event_inbox",tenant));
    }
    [Fact]
    public async Task Snapshot_insert_failure_rolls_back_inbox_and_returns_unavailable()
    {
        var conn=Guid.NewGuid();var credential=Guid.NewGuid();var key=Enumerable.Repeat((byte)26,32).ToArray();await Seed(conn,credential,Guid.NewGuid(),key);
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString)){await owner.OpenAsync();await using var reject=new NpgsqlCommand("ALTER TABLE integration.direct_event_work ADD CONSTRAINT synthetic_work_failure CHECK(false) NOT VALID",owner);await reject.ExecuteNonQueryAsync();}
        await using var ingress=NpgsqlDataSource.Create(await Ingress());await using var app=NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var store=new DirectEventInboxStore(ingress,new DirectInboxDedupGuard(app,_=>Task.FromResult<byte[]?>(key.ToArray())),(t,c,i,b,ct)=>Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v1:c3ludGhldGlj")));
        var body=Encoding.UTF8.GetBytes("{\"specversion\":\"1.0\",\"id\":\"e-1\",\"source\":\"urn:test\",\"type\":\"test\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{\"email\":\"x\"}}");
        var result=await store.AdmitAsync(new DirectVerificationResult(true,200,"OK",Guid.NewGuid(),tenant,conn,credential,1,body,"e-1",1),default);
        Assert.Equal(503,result.StatusCode);Assert.NotEqual(Guid.Empty,result.CorrelationId);Assert.Equal(0,await Count("integration.direct_event_inbox",tenant));
    }
    [Fact]
    public async Task Lost_commit_reply_returns_unavailable_then_retry_finds_the_single_receipt()
    {
        var conn=Guid.NewGuid();var credential=Guid.NewGuid();var key=Enumerable.Repeat((byte)30,32).ToArray();await Seed(conn,credential,Guid.NewGuid(),key);
        var original=new NpgsqlConnectionStringBuilder(await Ingress());
        await using var proxy=new PostgresCommitDropProxy(original.Host,original.Port);await proxy.StartAsync();
        var throughProxy=new NpgsqlConnectionStringBuilder(original.ConnectionString){Host="127.0.0.1",Port=proxy.Port,SslMode=SslMode.Disable,MaxPoolSize=1,Timeout=10,CommandTimeout=10};
        await using var ingress=NpgsqlDataSource.Create(throughProxy.ConnectionString);await using var app=NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var encryptions=0;var store=new DirectEventInboxStore(ingress,new DirectInboxDedupGuard(app,_=>Task.FromResult<byte[]?>(key.ToArray())),(t,c,i,b,ct)=>{encryptions++;return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v1:c3ludGhldGlj"));});
        var body=Encoding.UTF8.GetBytes("{\"specversion\":\"1.0\",\"id\":\"e-1\",\"source\":\"urn:test\",\"type\":\"test\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{\"email\":\"x\"}}");
        var verified=new DirectVerificationResult(true,200,"OK",Guid.NewGuid(),tenant,conn,credential,1,body,"e-1",1);
        var first=await store.AdmitAsync(verified,default).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(await proxy.Dropped.WaitAsync(TimeSpan.FromSeconds(5)));Assert.Equal(503,first.StatusCode);Assert.NotEqual(Guid.Empty,first.CorrelationId);
        Assert.Equal(1,await Count("integration.direct_event_inbox",tenant));Assert.Equal(1,await Count("integration.direct_event_work",tenant));Assert.Equal(1,encryptions);
        Guid persistedId;
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx);await using var read=new NpgsqlCommand("SELECT id FROM integration.direct_event_inbox WHERE tenant_id=$1",owner,tx);read.Parameters.AddWithValue(tenant);persistedId=Assert.IsType<Guid>(await read.ExecuteScalarAsync());}
        var retry=await store.AdmitAsync(verified,default).WaitAsync(TimeSpan.FromSeconds(20));Assert.Equal(202,retry.StatusCode);Assert.Equal("duplicate",retry.Status);Assert.NotNull(retry.InboxId);Assert.Equal(1,encryptions);Assert.Equal(persistedId,retry.InboxId.Value);
        Assert.Equal(1,await Count("integration.direct_event_inbox",tenant));Assert.Equal(1,await Count("integration.direct_event_work",tenant));
    }
    [Fact]
    public async Task Admission_uses_read_committed_even_when_ingress_role_defaults_to_repeatable_read()
    {
        var conn=Guid.NewGuid();var credential=Guid.NewGuid();var winnerInbox=Guid.NewGuid();
        var key=Enumerable.Repeat((byte)41,32).ToArray();await Seed(conn,credential,Guid.NewGuid(),key);
        var ingressConnectionString=await Ingress();var login=new NpgsqlConnectionStringBuilder(ingressConnectionString).Username!;
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"ALTER ROLE {PostgresFixture.Quote(login)} SET default_transaction_isolation = 'repeatable read'");}
        await using var ingress=NpgsqlDataSource.Create(ingressConnectionString);await using var app=NpgsqlDataSource.Create(db.ApplicationConnectionString);
        await using(var check=await ingress.OpenConnectionAsync())
        {
            await using(var show=new NpgsqlCommand("SHOW default_transaction_isolation",check))Assert.Equal("repeatable read",await show.ExecuteScalarAsync());
            await using var tx=await check.BeginTransactionAsync();
            await using var showTx=new NpgsqlCommand("SHOW transaction_isolation",check,tx);Assert.Equal("read committed",await showTx.ExecuteScalarAsync());
        }
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();
        await using var winner=await owner.BeginTransactionAsync();await Tenant(owner,winner);
        var body=Encoding.UTF8.GetBytes("{\"specversion\":\"1.0\",\"id\":\"e-1\",\"source\":\"urn:test\",\"type\":\"test\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{\"email\":\"x\"}}");
        var candidate=new DirectVerificationResult(true,200,"OK",Guid.NewGuid(),tenant,conn,credential,1,body,"e-1",1);
        var guard=new DirectInboxDedupGuard(app,_=>Task.FromResult<byte[]?>(key.ToArray()));
        var prepared=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store=new DirectEventInboxStore(ingress,guard,async (t,c,i,b,ct)=>
        {
            var digest=await guard.ComputeAsync(tenant,conn,"urn:test","e-1",ct);
            Assert.True(digest.Success);Assert.NotNull(digest.Digest);
            await using var insert=new NpgsqlCommand("SELECT status FROM integration.admit_direct_inbox($1,$2,$3,1,$4,$5,$6,1,'vault:v1:c3ludGhldGlj')",owner,winner);
            foreach(var value in new object[]{tenant,conn,credential,winnerInbox,digest.Digest,SHA256.HashData(body)})insert.Parameters.AddWithValue(value);
            Assert.Equal("accepted",await insert.ExecuteScalarAsync(ct));prepared.SetResult();
            return new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v1:c3ludGhldGlj");
        });
        var waiting=store.AdmitAsync(candidate,default);
        await prepared.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await using var observer=new NpgsqlConnection(db.AdminConnectionString);await observer.OpenAsync();
        var deadline=DateTime.UtcNow.AddSeconds(15);var blocked=false;
        while(DateTime.UtcNow<deadline)
        {
            await using var check=new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE usename=$1 AND wait_event_type='Lock' AND $2=ANY(pg_blocking_pids(pid)))",observer);
            check.Parameters.AddWithValue(login);check.Parameters.AddWithValue(owner.ProcessID);
            if((await check.ExecuteScalarAsync()) is true){blocked=true;break;}
            Assert.False(waiting.IsCompleted,"Admission finished before waiting on winner's authority lock.");await Task.Delay(20);
        }
        Assert.True(blocked,"Admission did not wait on the expected authority lock.");await winner.CommitAsync();
        var result=await waiting.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(202,result.StatusCode);Assert.Equal("duplicate",result.Status);Assert.Equal(winnerInbox,result.InboxId);
        Assert.Equal(1,await Count("integration.direct_event_inbox",tenant));Assert.Equal(1,await Count("integration.direct_event_work",tenant));
    }
    [Fact]
    public async Task Ingress_admission_sql_fails_closed_on_repeatable_read_before_stale_identity_can_be_accepted()
    {
        var conn=Guid.NewGuid();var credential=Guid.NewGuid();var key=Enumerable.Repeat((byte)43,32).ToArray();
        await Seed(conn,credential,Guid.NewGuid(),key);
        await using var ingress=NpgsqlDataSource.Create(await Ingress());await using var app=NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var digest=await new DirectInboxDedupGuard(app,_=>Task.FromResult<byte[]?>(key.ToArray())).ComputeAsync(tenant,conn,"urn:test","e-1",default);
        Assert.True(digest.Success);Assert.NotNull(digest.Digest);
        var hash=SHA256.HashData("synthetic-body"u8);var winnerInbox=Guid.NewGuid();
        await using var stale=await ingress.OpenConnectionAsync();await using var staleTx=await stale.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        // Establish a repeatable-read snapshot before the winning admission commits.
        await using(var snapshot=new NpgsqlCommand("SELECT count(*) FROM pg_class",stale,staleTx))await snapshot.ExecuteScalarAsync();
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx);
            await using var admit=new NpgsqlCommand("SELECT status FROM integration.admit_direct_inbox($1,$2,$3,1,$4,$5,$6,1,'vault:v1:c3ludGhldGlj')",owner,tx);
            foreach(var value in new object[]{tenant,conn,credential,winnerInbox,digest.Digest,hash})admit.Parameters.AddWithValue(value);
            Assert.Equal("accepted",await admit.ExecuteScalarAsync());await tx.CommitAsync();
        }
        await using var retry=new NpgsqlCommand("SELECT status FROM platform.ingress_direct_inbox_admit($1,$2,$3,1,$4,$5,$6,1,'vault:v1:c3ludGhldGlj')",stale,staleTx);
        foreach(var value in new object[]{tenant,conn,credential,Guid.NewGuid(),digest.Digest,hash})retry.Parameters.AddWithValue(value);
        var error=await Assert.ThrowsAsync<PostgresException>(()=>retry.ExecuteScalarAsync());
        Assert.Equal("25001",error.SqlState);Assert.Contains("DIRECT_INGRESS_ISOLATION_UNSUPPORTED",error.MessageText);
        await staleTx.RollbackAsync();
        Assert.Equal(1,await Count("integration.direct_event_inbox",tenant));Assert.Equal(1,await Count("integration.direct_event_work",tenant));
    }
    [Fact]
    public async Task Ingress_probe_sql_fails_closed_on_repeatable_read()
    {
        var conn=Guid.NewGuid();var credential=Guid.NewGuid();var key=Enumerable.Repeat((byte)44,32).ToArray();
        await Seed(conn,credential,Guid.NewGuid(),key);
        await using var ingress=NpgsqlDataSource.Create(await Ingress());
        await using var c=await ingress.OpenConnectionAsync();await using var tx=await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        await using var probe=new NpgsqlCommand("SELECT status FROM platform.ingress_direct_inbox_probe($1,$2,$3,1,$4,$5,1)",c,tx);
        foreach(var value in new object[]{tenant,conn,credential,new byte[32],new byte[32]})probe.Parameters.AddWithValue(value);
        var error=await Assert.ThrowsAsync<PostgresException>(()=>probe.ExecuteScalarAsync());
        Assert.Equal("25001",error.SqlState);Assert.Contains("DIRECT_INGRESS_ISOLATION_UNSUPPORTED",error.MessageText);
        await tx.RollbackAsync();
        Assert.Equal(0,await Count("integration.direct_event_inbox",tenant));Assert.Equal(0,await Count("integration.direct_event_work",tenant));
    }
    private async Task<string> Ingress()
    {
        var login="ingress_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE crm_direct_inbox_ingress NOLOGIN; CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT crm_direct_inbox_ingress TO {PostgresFixture.Quote(login)}; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,"GRANT USAGE ON SCHEMA platform TO crm_direct_inbox_ingress; GRANT EXECUTE ON FUNCTION platform.ingress_direct_inbox_probe(uuid,uuid,uuid,bigint,bytea,bytea,integer), platform.ingress_direct_inbox_admit(uuid,uuid,uuid,bigint,uuid,bytea,bytea,integer,text) TO crm_direct_inbox_ingress");}
        return new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString;
    }
    private async Task Seed(Guid connection,Guid reference,Guid workflow,byte[] key)
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        await using(var keyInsert=new NpgsqlCommand("INSERT INTO integration.direct_inbox_dedup_authority(singleton,key_version,fingerprint) VALUES(true,1,$1)",c))
        {keyInsert.Parameters.AddWithValue(DirectInboxDedupKey.Fingerprint(key));await keyInsert.ExecuteNonQueryAsync();}
        await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx);
        foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'test','https://example.test','active')", "INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,gen_random_uuid(),'test','test','inbound-hmac',decode(repeat('00',32),'hex'),1,'published')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,'synthetic','active')", "INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema) VALUES($1,$2,1,'urn:test','test','/email','{\"type\":\"object\",\"required\":[\"email\"]}'::jsonb)", "INSERT INTO integration.direct_event_subscriptions(tenant_id,connection_id,schema_version,workflow_id,workflow_version) VALUES($1,$2,1,$4,1)"})
        {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);if(sql.Contains("$4")){cmd.Parameters.AddWithValue(reference);cmd.Parameters.AddWithValue(workflow);}await cmd.ExecuteNonQueryAsync();}await tx.CommitAsync();
    }
    private async Task Tenant(NpgsqlConnection c,NpgsqlTransaction tx)
    {await using var cmd=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx);cmd.Parameters.AddWithValue(tenant.ToString());await cmd.ExecuteNonQueryAsync();}
}
