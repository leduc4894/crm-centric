using System.Net;
using System.Net.Http.Json;
using Integration.Fixtures;
using System.Text;
using System.Text.Json;
using Npgsql;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectInboxRotationTests() : DefinitionEndpointFixture(durableCommits:true)
{
    private async Task<(Guid connection,Guid inbox)> AddInbox()
    {
        using var response=await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}",scope:"integrations.install");
        Assert.Equal(HttpStatusCode.Created,response.StatusCode);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());var connection=json.RootElement.GetProperty("id").GetGuid();var inbox=Guid.NewGuid();
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();
        await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        await Run(c,tx,"UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2",tenant,connection);
        await Run(c,tx,"INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1)",tenant,inbox,connection,new byte[32],new byte[32]);
        await Run(c,tx,"INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)",tenant,inbox,Guid.NewGuid());
        await tx.CommitAsync();return(connection,inbox);
    }
    private static async Task<object?> Run(NpgsqlConnection c,NpgsqlTransaction tx,string sql,params object[] args){await using var command=new NpgsqlCommand(sql,c,tx);foreach(var a in args)command.Parameters.AddWithValue(a);return await command.ExecuteScalarAsync();}
    [Fact]
    public async Task Rotation_updates_only_matching_ciphertext_and_audits_without_mutating_work()
    {
        var (connection,inbox)=await AddInbox();await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);
        var plain=Encoding.UTF8.GetBytes("synthetic event");byte[]? returned=null;
        var worker=new DirectInboxRotation(source,
            (t,c,i,cipher,ct)=>{Assert.Equal((tenant,connection,inbox),(t,c,i));Assert.Equal("vault:v1:synthetic",cipher);returned=plain.ToArray();return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Plaintext:returned));},
            (t,c,i,body,ct)=>{Assert.Equal((tenant,connection,inbox),(t,c,i));Assert.Equal(plain,body);return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v2:synthetic"));});
        var result=await worker.RotateAsync(tenant,inbox,Guid.NewGuid(),default);Assert.True(result.Success);Assert.Equal("OK",result.Reason);Assert.All(returned!,b=>Assert.Equal(0,b));
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        Assert.Equal("vault:v2:synthetic",await Run(c,tx,"SELECT ciphertext FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2",tenant,inbox));
        Assert.Equal(1L,await Run(c,tx,"SELECT count(*) FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2 AND state='pending'",tenant,inbox));
        Assert.Equal(1L,await Run(c,tx,"SELECT count(*) FROM integration.direct_inbox_rotation_audit WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
    }
    [Theory]
    [InlineData("hold")] [InlineData("disable")] [InlineData("replace")] [InlineData("purge")]
    public async Task Concurrent_changes_are_not_overwritten(string change)
    {
        var (connection,inbox)=await AddInbox();await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[]? captured=null;
        var worker=new DirectInboxRotation(source,(t,c,i,body,ct)=>{captured=Encoding.UTF8.GetBytes("synthetic");return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Plaintext:captured));},
            async(t,c,i,body,ct)=>{entered.TrySetResult();await resume.Task.WaitAsync(ct);return new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v2:synthetic");});
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(20));var operation=worker.RotateAsync(tenant,inbox,Guid.NewGuid(),limit.Token);await entered.Task.WaitAsync(limit.Token);
        await using(var db2=new NpgsqlConnection(db.MigrationConnectionString))
        {await db2.OpenAsync(limit.Token);await using var tx=await db2.BeginTransactionAsync(limit.Token);await Run(db2,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
         if(change=="disable")await Run(db2,tx,"UPDATE integration.direct_connections SET state='disabled' WHERE tenant_id=$1 AND id=$2",tenant,connection);
         if(change=="hold")await Run(db2,tx,"UPDATE integration.direct_event_inbox SET legal_hold=true WHERE tenant_id=$1 AND id=$2",tenant,inbox);
         if(change=="replace")await Run(db2,tx,"UPDATE integration.direct_event_inbox SET ciphertext='vault:v3:competing' WHERE tenant_id=$1 AND id=$2",tenant,inbox);
         if(change=="purge")await Run(db2,tx,"UPDATE integration.direct_event_inbox SET ciphertext=NULL WHERE tenant_id=$1 AND id=$2",tenant,inbox);
         await tx.CommitAsync(limit.Token);}
        resume.TrySetResult();var result=await operation;Assert.False(result.Success);Assert.Equal("DIRECT_ROTATION_STALE",result.Reason);Assert.All(captured!,b=>Assert.Equal(0,b));
        await using var c2=new NpgsqlConnection(db.MigrationConnectionString);await c2.OpenAsync();await using var check=await c2.BeginTransactionAsync();await Run(c2,check,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        Assert.Equal(0L,await Run(c2,check,"SELECT count(*) FROM integration.direct_inbox_rotation_audit WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
        Assert.Equal(1L,await Run(c2,check,"SELECT count(*) FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2 AND state='pending'",tenant,inbox));
    }
    [Fact]
    public async Task Provider_failure_and_foreign_tenant_fail_closed()
    {
        var (_,inbox)=await AddInbox();await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);var calls=0;
        var worker=new DirectInboxRotation(source,(t,c,i,body,ct)=>{calls++;return Task.FromResult(new DirectInboxTransitResult(false,"unavailable",Guid.NewGuid()));},(t,c,i,body,ct)=>throw new Exception("unreachable"));
        var foreign=await worker.RotateAsync(other,inbox,Guid.NewGuid(),default);Assert.False(foreign.Success);Assert.Equal(0,calls);
        var failed=await worker.RotateAsync(tenant,inbox,Guid.NewGuid(),default);Assert.False(failed.Success);Assert.Equal("DIRECT_ROTATION_UNAVAILABLE",failed.Reason);Assert.NotEqual(Guid.Empty,failed.CorrelationId);Assert.Equal(1,calls);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        Assert.Equal("vault:v1:synthetic",await Run(c,tx,"SELECT ciphertext FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2",tenant,inbox));
    }
    [Fact]
    public async Task Real_openbao_rotates_bound_ciphertext_and_old_key_stays_readable()
    {
        var (connection,inbox)=await AddInbox();await using var bao=new OpenBaoFixture();await bao.StartAsync();await bao.InitializeAsync();await bao.UnsealAsync();using var admin=bao.CreateOperatorClient();
        async Task Configure(string path,object body){using var response=await admin.PostAsJsonAsync("v1/"+path,body);response.EnsureSuccessStatusCode();}
        await Configure("sys/mounts/inbox-transit",new{type="transit"});await Configure("inbox-transit/keys/inbox",new{type="aes256-gcm96"});await Configure("sys/auth/approle",new{type="approle"});
        async Task<OpenBaoIdentity> Identity(string role,string path)
        {await Configure("sys/policies/acl/"+role,new{policy=$"path \"{path}\" {{ capabilities = [\"update\"] }}"});await Configure("auth/approle/role/"+role,new{token_policies=role,token_ttl=900,token_max_ttl=3600,secret_id_num_uses=1,secret_id_ttl=300});
         var id=await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/"+role+"/role-id");using var request=new HttpRequestMessage(HttpMethod.Post,"v1/auth/approle/role/"+role+"/secret-id");request.Headers.Add("X-Vault-Wrap-TTL","5m");using var wrap=await admin.SendAsync(request);wrap.EnsureSuccessStatusCode();var data=await wrap.Content.ReadFromJsonAsync<JsonElement>();return new(bao.Address,bao.Authority,role,id.GetProperty("data").GetProperty("role_id").GetString()!,data.GetProperty("wrap_info").GetProperty("token").GetString()!);}
        using var enc=await Identity("rotation-encrypt","inbox-transit/encrypt/inbox");using var dec=await Identity("rotation-decrypt","inbox-transit/decrypt/inbox");var transit=new DirectInboxTransit(enc,dec);var plaintext=Encoding.UTF8.GetBytes("synthetic data");
        var first=await transit.EncryptAsync(tenant,connection,inbox,plaintext,default);Assert.True(first.Success);Assert.StartsWith("vault:v1:",first.Ciphertext);
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString)){await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());await Run(c,tx,"UPDATE integration.direct_event_inbox SET ciphertext=$3 WHERE tenant_id=$1 AND id=$2",tenant,inbox,first.Ciphertext!);await tx.CommitAsync();}
        await Configure("inbox-transit/keys/inbox/rotate",new{});
        await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);var worker=new DirectInboxRotation(source,transit.DecryptAsync,transit.EncryptAsync);
        var result=await worker.RotateAsync(tenant,inbox,Guid.NewGuid(),default);Assert.True(result.Success);
        await using var check=new NpgsqlConnection(db.MigrationConnectionString);await check.OpenAsync();await using var read=await check.BeginTransactionAsync();await Run(check,read,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        var rotated=(string)(await Run(check,read,"SELECT ciphertext FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2",tenant,inbox))!;Assert.StartsWith("vault:v2:",rotated);
        var restored=await transit.DecryptAsync(tenant,connection,inbox,rotated,default);Assert.True(restored.Success);Assert.Equal(plaintext,restored.Plaintext);
        var old=await transit.DecryptAsync(tenant,connection,inbox,first.Ciphertext!,default);Assert.True(old.Success);Assert.Equal(plaintext,old.Plaintext);
        var wrong=await transit.DecryptAsync(other,connection,inbox,rotated,default);Assert.False(wrong.Success);
    }

    [Fact]
    public async Task Concurrent_workers_have_one_winner_and_one_audit_entry()
    {
        var (_,inbox)=await AddInbox();await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var count=0;
        var worker=new DirectInboxRotation(source,(t,c,i,body,ct)=>Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Plaintext:Encoding.UTF8.GetBytes("synthetic"))),
          async(t,c,i,body,ct)=>{if(Interlocked.Increment(ref count)==2)entered.TrySetResult();await release.Task.WaitAsync(ct);return new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v2:synthetic");});
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(20));var one=worker.RotateAsync(tenant,inbox,Guid.NewGuid(),limit.Token);var two=worker.RotateAsync(tenant,inbox,Guid.NewGuid(),limit.Token);
        await entered.Task.WaitAsync(limit.Token);release.TrySetResult();var results=await Task.WhenAll(one,two);Assert.Single(results,x=>x.Success);Assert.Single(results,x=>x.Reason=="DIRECT_ROTATION_STALE");
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        Assert.Equal(1L,await Run(c,tx,"SELECT count(*) FROM integration.direct_inbox_rotation_audit WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
    }
    [Fact]
    public async Task Rotation_is_owner_only_and_audit_does_not_record_ciphertext()
    {
        var (connection,inbox)=await AddInbox();
        await using(var app=new NpgsqlConnection(db.ApplicationConnectionString))
        {await app.OpenAsync();await using var deny=new NpgsqlCommand("SELECT integration.rotate_direct_inbox_payload($1,$2,$3,$4,$5,$6)",app);foreach(var a in new object[]{tenant,inbox,connection,"vault:v1:synthetic","vault:v2:synthetic",Guid.NewGuid()})deny.Parameters.AddWithValue(a);
         var error=await Assert.ThrowsAsync<PostgresException>(()=>deny.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);}
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        Assert.Equal(true,await Run(c,tx,"SELECT integration.rotate_direct_inbox_payload($1,$2,$3,$4,$5,$6)",tenant,inbox,connection,"vault:v1:synthetic","vault:v2:synthetic",Guid.NewGuid()));await tx.CommitAsync();
        await using var audit=await c.BeginTransactionAsync();await Run(c,audit,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        var text=(string)(await Run(c,audit,"SELECT row_to_json(a)::text FROM integration.direct_inbox_rotation_audit a WHERE a.tenant_id=$1 AND a.inbox_id=$2",tenant,inbox))!;
        Assert.DoesNotContain("synthetic",text);Assert.DoesNotContain("ciphertext",text);Assert.DoesNotContain("body",text);
    }

    [Fact]
    public async Task Unexpected_provider_exception_is_redacted_and_plaintext_is_cleared()
    {
        var (_,inbox)=await AddInbox();await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);byte[]? captured=null;
        var worker=new DirectInboxRotation(source,(t,c,i,body,ct)=>{captured=Encoding.UTF8.GetBytes("synthetic-private-data");return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Plaintext:captured));},
            (t,c,i,body,ct)=>throw new ApplicationException("synthetic-private-data"));
        var result=await worker.RotateAsync(tenant,inbox,Guid.NewGuid(),default);Assert.False(result.Success);Assert.Equal("DIRECT_ROTATION_UNAVAILABLE",result.Reason);Assert.DoesNotContain("synthetic-private-data",result.ToString());Assert.All(captured!,b=>Assert.Equal(0,b));
    }

    [Fact]
    public async Task Lost_commit_response_retry_returns_original_operation_without_duplicate_audit()
    {
        var (_,inbox)=await AddInbox();var original=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString);
        await using var proxy=new PostgresCommitDropProxy(original.Host!,original.Port);await proxy.StartAsync();
        var connection=new NpgsqlConnectionStringBuilder(original.ConnectionString){Host="127.0.0.1",Port=proxy.Port,SslMode=SslMode.Disable,MaxPoolSize=1,Timeout=10,CommandTimeout=10};
        await using var source=NpgsqlDataSource.Create(connection.ConnectionString);var decryptions=0;var encryptions=0;
        var worker=new DirectInboxRotation(source,(t,c,i,cipher,ct)=>{decryptions++;return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Plaintext:Encoding.UTF8.GetBytes("synthetic")));},
            (t,c,i,body,ct)=>{encryptions++;return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v2:synthetic"));});
        var op=Guid.NewGuid();var first=await worker.RotateAsync(tenant,inbox,op,default).WaitAsync(TimeSpan.FromSeconds(20));Assert.True(await proxy.Dropped.WaitAsync(TimeSpan.FromSeconds(5)));Assert.False(first.Success);Assert.Equal("DIRECT_ROTATION_UNAVAILABLE",first.Reason);
        var retry=await worker.RotateAsync(tenant,inbox,op,default).WaitAsync(TimeSpan.FromSeconds(20));Assert.True(retry.Success);Assert.Equal(op,retry.CorrelationId);Assert.Equal(1,decryptions);Assert.Equal(1,encryptions);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        Assert.Equal(1L,await Run(c,tx,"SELECT count(*) FROM integration.direct_inbox_rotation_audit WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
    }
    [Fact]
    public async Task Already_current_key_is_a_safe_idempotent_noop()
    {
        var (_,inbox)=await AddInbox();await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);
        var worker=new DirectInboxRotation(source,(t,c,i,body,ct)=>Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Plaintext:Encoding.UTF8.GetBytes("synthetic"))),
            (t,c,i,body,ct)=>Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v1:c3RpbGw=")));
        var result=await worker.RotateAsync(tenant,inbox,Guid.NewGuid(),default);Assert.True(result.Success);Assert.Equal("DIRECT_ROTATION_CURRENT",result.Reason);
    }
    [Theory]
    [InlineData("direct")] [InlineData("public")] [InlineData("column")] [InlineData("function")] [InlineData("rls")]
    public async Task App_and_owner_validation_reject_rotation_audit_privilege_or_missing_force_rls(string change)
    {
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString)){await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,"CREATE ROLE crm_direct_inbox_ingress NOLOGIN");}
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();await using var app=new NpgsqlConnection(db.ApplicationConnectionString);await app.OpenAsync();
        await DirectInboxAppRoleGrants.ValidateSelfAsync(app,default);await DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true);
        var role=PostgresFixture.Quote(db.ApplicationRole);var sql=change switch {
            "direct"=>$"GRANT SELECT ON integration.direct_inbox_rotation_audit TO {role}",
            "public"=>"GRANT SELECT ON integration.direct_inbox_rotation_audit TO PUBLIC",
            "column"=>$"GRANT SELECT (inbox_id) ON integration.direct_inbox_rotation_audit TO {role}",
            "function"=>"GRANT EXECUTE ON FUNCTION integration.rotate_direct_inbox_payload(uuid,uuid,uuid,text,text,uuid) TO PUBLIC",
            _=>"ALTER TABLE integration.direct_inbox_rotation_audit NO FORCE ROW LEVEL SECURITY"};
        await PostgresFixture.ExecuteAsync(owner,sql);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectInboxAppRoleGrants.ValidateSelfAsync(app,default));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }

    [Fact]
    public async Task Ingress_and_dispatch_reject_unprotected_rotation_audit()
    {
        var ingress="ri_"+Guid.NewGuid().ToString("N");var dispatch="rd_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE crm_direct_inbox_ingress NOLOGIN; CREATE ROLE crm_direct_event_dispatch NOLOGIN; CREATE ROLE {PostgresFixture.Quote(ingress)} LOGIN PASSWORD '{password}'; CREATE ROLE {PostgresFixture.Quote(dispatch)} LOGIN PASSWORD '{password}'; GRANT crm_direct_inbox_ingress TO {PostgresFixture.Quote(ingress)}; GRANT crm_direct_event_dispatch TO {PostgresFixture.Quote(dispatch)}; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(ingress)},{PostgresFixture.Quote(dispatch)}");}
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();
        await PostgresFixture.ExecuteAsync(owner,"GRANT USAGE ON SCHEMA platform TO crm_direct_inbox_ingress,crm_direct_event_dispatch; GRANT EXECUTE ON FUNCTION platform.ingress_direct_inbox_probe(uuid,uuid,uuid,bigint,bytea,bytea,integer),platform.ingress_direct_inbox_admit(uuid,uuid,uuid,bigint,uuid,bytea,bytea,integer,text) TO crm_direct_inbox_ingress; GRANT EXECUTE ON FUNCTION platform.dispatch_direct_event_claim(uuid,text,integer),platform.dispatch_direct_event_payload(uuid,uuid,uuid,integer,uuid),platform.dispatch_direct_event_complete(uuid,uuid,uuid,integer,uuid) TO crm_direct_event_dispatch");
        await using var a=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=ingress,Password=password}.ConnectionString);await a.OpenAsync();
        await using var b=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=dispatch,Password=password}.ConnectionString);await b.OpenAsync();
        await DirectInboxIngressRoleGrants.ValidateSelfAsync(a,default);await DirectEventDispatchRoleGrants.ValidateSelfAsync(b,default);
        await PostgresFixture.ExecuteAsync(owner,"ALTER TABLE integration.direct_inbox_rotation_audit NO FORCE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectInboxIngressRoleGrants.ValidateSelfAsync(a,default));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectEventDispatchRoleGrants.ValidateSelfAsync(b,default));
    }

    [Fact]
    public async Task Current_key_operation_id_cannot_be_reused_for_another_inbox()
    {
        var (_,first)=await AddInbox();var (_,second)=await AddInbox();await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);
        var worker=new DirectInboxRotation(source,(t,c,i,body,ct)=>Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Plaintext:Encoding.UTF8.GetBytes("synthetic"))),
          (t,c,i,body,ct)=>Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v1:c3RpbGw=")));
        var op=Guid.NewGuid();var initial=await worker.RotateAsync(tenant,first,op,default);Assert.True(initial.Success);Assert.Equal("DIRECT_ROTATION_CURRENT",initial.Reason);
        var conflict=await worker.RotateAsync(tenant,second,op,default);Assert.False(conflict.Success);Assert.Equal("DIRECT_ROTATION_OPERATION_CONFLICT",conflict.Reason);
    }
    [Fact]
    public async Task Concurrent_current_key_operations_have_one_receipt()
    {
        var (_,inbox)=await AddInbox();await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var count=0;
        var worker=new DirectInboxRotation(source,(t,c,i,body,ct)=>Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Plaintext:Encoding.UTF8.GetBytes("synthetic"))),
          async(t,c,i,body,ct)=>{if(Interlocked.Increment(ref count)==2)entered.TrySetResult();await release.Task.WaitAsync(ct);return new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v1:c3RpbGw=");});
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));var op=Guid.NewGuid();var a=worker.RotateAsync(tenant,inbox,op,timeout.Token);var b=worker.RotateAsync(tenant,inbox,op,timeout.Token);await entered.Task.WaitAsync(timeout.Token);release.TrySetResult();
        var results=await Task.WhenAll(a,b);Assert.All(results,x=>{Assert.True(x.Success);Assert.Equal("DIRECT_ROTATION_CURRENT",x.Reason);});
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Run(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());Assert.Equal(1L,await Run(c,tx,"SELECT count(*) FROM integration.direct_inbox_rotation_audit WHERE tenant_id=$1 AND inbox_id=$2 AND correlation_id=$3",tenant,inbox,op));
    }
    [Fact]
    public async Task Lost_noop_commit_response_retry_returns_same_receipt()
    {
        var (_,inbox)=await AddInbox();var original=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString);await using var proxy=new PostgresCommitDropProxy(original.Host!,original.Port);await proxy.StartAsync();
        var connection=new NpgsqlConnectionStringBuilder(original.ConnectionString){Host="127.0.0.1",Port=proxy.Port,SslMode=SslMode.Disable,MaxPoolSize=1,Timeout=10,CommandTimeout=10};await using var source=NpgsqlDataSource.Create(connection.ConnectionString);
        var decryptions=0;var worker=new DirectInboxRotation(source,(t,c,i,body,ct)=>{decryptions++;return Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Plaintext:Encoding.UTF8.GetBytes("synthetic")));},
          (t,c,i,body,ct)=>Task.FromResult(new DirectInboxTransitResult(true,"OK",Guid.NewGuid(),Ciphertext:"vault:v1:c3RpbGw=")));
        var op=Guid.NewGuid();var first=await worker.RotateAsync(tenant,inbox,op,default).WaitAsync(TimeSpan.FromSeconds(20));Assert.True(await proxy.Dropped.WaitAsync(TimeSpan.FromSeconds(5)));Assert.False(first.Success);
        var retry=await worker.RotateAsync(tenant,inbox,op,default).WaitAsync(TimeSpan.FromSeconds(20));Assert.True(retry.Success);Assert.Equal("DIRECT_ROTATION_CURRENT",retry.Reason);Assert.Equal(1,decryptions);
    }

}
