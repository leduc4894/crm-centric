using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class DirectActionDeliveryApiTests() : DefinitionEndpointFixture(durableCommits: true, enableDirectConnectionLifecycle: true)
{
    [Fact]
    public async Task ListRequiresScopeAndReturnsOnlySelectedTenantSafeMetadata()
    {
        const string path="/api/v1/integrations/actions";
        using var denied=await Send(HttpMethod.Get,path); Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);
        using var agent=await Send(HttpMethod.Get,path,subject:"agent",scope:"integrations.install"); Assert.Equal(HttpStatusCode.Forbidden,agent.StatusCode);
        using var result=await Send(HttpMethod.Get,path,scope:"integrations.install"); Assert.Equal(HttpStatusCode.OK,result.StatusCode);
        Assert.Equal("no-store",result.Headers.CacheControl?.ToString());
        using var json=JsonDocument.Parse(await result.Content.ReadAsStringAsync());
        Assert.Equal(0,json.RootElement.GetProperty("items").GetArrayLength());
        Assert.Equal(JsonValueKind.Null,json.RootElement.GetProperty("nextCursor").ValueKind);
        using var invalid=await Send(HttpMethod.Get,path+"?limit=101",scope:"integrations.install"); Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);
        await using var dbOwner=new NpgsqlConnection(db.MigrationConnectionString); await dbOwner.OpenAsync();
        await using var privileges=new NpgsqlCommand("SELECT has_function_privilege('public','platform.list_direct_actions(uuid,uuid,integer,text,text)','EXECUTE'),has_function_privilege($1,'platform.list_direct_actions(uuid,uuid,integer,text,text)','EXECUTE'),has_table_privilege($1,'integration.direct_action_outbox','SELECT')",dbOwner);
        privileges.Parameters.AddWithValue(new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString).Username!);
        await using var reader=await privileges.ExecuteReaderAsync(); Assert.True(await reader.ReadAsync()); Assert.False(reader.GetBoolean(0)); Assert.True(reader.GetBoolean(1)); Assert.False(reader.GetBoolean(2));
    }
    [Fact]
    public async Task StatusRequiresInstallScopeAndOwnerInSelectedTenant()
    {
        var path = $"/api/v1/integrations/actions/{Guid.NewGuid():D}";
        using var noScope = await Send(HttpMethod.Get,path);
        Assert.Equal(HttpStatusCode.Forbidden,noScope.StatusCode);
        Assert.Equal("no-store",noScope.Headers.CacheControl?.ToString());
        using var agent = await Send(HttpMethod.Get,path,subject:"agent",scope:"integrations.install");
        Assert.Equal(HttpStatusCode.Forbidden,agent.StatusCode);
        using var missing = await Send(HttpMethod.Get,path,scope:"integrations.install");
        Assert.Equal(HttpStatusCode.NotFound,missing.StatusCode);
        Assert.Equal("no-store",missing.Headers.CacheControl?.ToString());
    }
    [Fact]
    public async Task StatusIsTenantScopedAndExposesOnlySafeMetadata()
    {
        var action=Guid.NewGuid();var secondAction=Guid.NewGuid();var connection=Guid.NewGuid();
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();
            await using(var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){setting.Parameters.AddWithValue(tenant.ToString());await setting.ExecuteNonQueryAsync();}
            foreach(var sql in new[]{
                "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')",
                "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/receive','/email','{}','{}')",
                "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
            {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
            await using(var grant=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx)){grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(connection);grant.Parameters.AddWithValue(Guid.NewGuid());await grant.ExecuteNonQueryAsync();}
            await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c2VjcmV0')",c,tx)){foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
            await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c2VjcmV0')",c,tx)){foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),secondAction,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
            await tx.CommitAsync();
        }
        var path=$"/api/v1/integrations/actions/{action:D}";
        using(var list=await Send(HttpMethod.Get,"/api/v1/integrations/actions?limit=1",scope:"integrations.install"))
        {
            Assert.Equal(HttpStatusCode.OK,list.StatusCode);
            using var page=JsonDocument.Parse(await list.Content.ReadAsStringAsync());
            var item=Assert.Single(page.RootElement.GetProperty("items").EnumerateArray());
            var firstId=item.GetProperty("actionId").GetGuid(); Assert.Equal(5,item.EnumerateObject().Count());
            var cursor=page.RootElement.GetProperty("nextCursor").GetString(); Assert.False(string.IsNullOrEmpty(cursor));
            using var next=await Send(HttpMethod.Get,"/api/v1/integrations/actions?limit=1&cursor="+WebUtility.UrlEncode(cursor),scope:"integrations.install");
            Assert.Equal(HttpStatusCode.OK,next.StatusCode); using var nextPage=JsonDocument.Parse(await next.Content.ReadAsStringAsync());
            var secondId=Assert.Single(nextPage.RootElement.GetProperty("items").EnumerateArray()).GetProperty("actionId").GetGuid();
            Assert.Equal(new[]{action,secondAction}.OrderBy(x=>x),new[]{firstId,secondId}.OrderBy(x=>x));
            Assert.Equal(JsonValueKind.Null,nextPage.RootElement.GetProperty("nextCursor").ValueKind);
            using var foreignCursor=await Send(HttpMethod.Get,"/api/v1/integrations/actions?cursor="+WebUtility.UrlEncode(cursor),subject:"other",selected:other.ToString(),scope:"integrations.install");
            Assert.Equal(HttpStatusCode.BadRequest,foreignCursor.StatusCode);
        }
        using(var foreignList=await Send(HttpMethod.Get,"/api/v1/integrations/actions",subject:"other",selected:other.ToString(),scope:"integrations.install"))
        {
            Assert.Equal(HttpStatusCode.OK,foreignList.StatusCode);
            using var page=JsonDocument.Parse(await foreignList.Content.ReadAsStringAsync()); Assert.Empty(page.RootElement.GetProperty("items").EnumerateArray());
        }
        using var read=await Send(HttpMethod.Get,path,scope:"integrations.install");Assert.Equal(HttpStatusCode.OK,read.StatusCode);
        Assert.Equal("no-store",read.Headers.CacheControl?.ToString());Assert.Equal("\"v1\"",read.Headers.ETag?.ToString());
        using var json=JsonDocument.Parse(await read.Content.ReadAsStringAsync());var root=json.RootElement;
        Assert.Equal(action,root.GetProperty("actionId").GetGuid());Assert.Equal("pending",root.GetProperty("state").GetString());
        Assert.Equal(5,root.EnumerateObject().Count());Assert.False(root.TryGetProperty("ciphertext",out _));
        using var foreign=await Send(HttpMethod.Get,path,subject:"other",selected:other.ToString(),scope:"integrations.install");Assert.Equal(HttpStatusCode.NotFound,foreign.StatusCode);
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString)) {await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await using(var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){setting.Parameters.AddWithValue(tenant.ToString());await setting.ExecuteNonQueryAsync();}await using var mark=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET state='outcome_unknown' WHERE tenant_id=$1 AND id=$2",c,tx);mark.Parameters.AddWithValue(tenant);mark.Parameters.AddWithValue(action);await mark.ExecuteNonQueryAsync();await using var attempt=new NpgsqlCommand("INSERT INTO integration.direct_action_attempt(tenant_id,action_id,attempt,permit_id,result,correlation_id,finished_at) VALUES($1,$2,1,gen_random_uuid(),'outcome_unknown',gen_random_uuid(),clock_timestamp())",c,tx);attempt.Parameters.AddWithValue(tenant);attempt.Parameters.AddWithValue(action);await attempt.ExecuteNonQueryAsync();await tx.CommitAsync();}
        var reconcile=path+"/reconciliation";var key=Guid.NewGuid().ToString("D");
        const string body="{\"outcome\":\"confirmed_success\",\"reason\":\"Verified with receiver\"}";
        var secondKey=Guid.NewGuid().ToString("D");
        var racers=await Task.WhenAll(Send(HttpMethod.Post,reconcile,body,match:["\"v2\""],idempotencyKeys:[key],scope:"integrations.install"),Send(HttpMethod.Post,reconcile,body,match:["\"v2\""],idempotencyKeys:[secondKey],scope:"integrations.install"));
        using var first=racers[0];using var second=racers[1];
        Assert.Equal(1,racers.Count(r=>r.StatusCode==HttpStatusCode.OK));Assert.Equal(1,racers.Count(r=>r.StatusCode==HttpStatusCode.PreconditionFailed));
        var resolved=first.StatusCode==HttpStatusCode.OK?first:second;if(!ReferenceEquals(resolved,first))key=secondKey;
        Assert.Equal("\"v3\"",resolved.Headers.ETag?.ToString());
        using var resolvedDoc=JsonDocument.Parse(await resolved.Content.ReadAsStringAsync());var reconcileCorrelation=resolvedDoc.RootElement.GetProperty("correlationId").GetString();
        using var after=await Send(HttpMethod.Get,path,scope:"integrations.install");using var afterDoc=JsonDocument.Parse(await after.Content.ReadAsStringAsync());Assert.Equal(reconcileCorrelation,afterDoc.RootElement.GetProperty("correlationId").GetString());
        using var duplicate=await Send(HttpMethod.Post,reconcile,body,match:["\"v2\""],idempotencyKeys:[key],scope:"integrations.install");Assert.Equal(HttpStatusCode.OK,duplicate.StatusCode);Assert.Equal("\"v3\"",duplicate.Headers.ETag?.ToString());
        using var conflict=await Send(HttpMethod.Post,reconcile,body.Replace("Verified with receiver","Changed reason"),match:["\"v2\""],idempotencyKeys:[key],scope:"integrations.install");Assert.Equal(HttpStatusCode.Conflict,conflict.StatusCode);
        using var stale=await Send(HttpMethod.Post,reconcile,body,match:["\"v2\""],idempotencyKeys:[Guid.NewGuid().ToString("D")],scope:"integrations.install");Assert.Equal(HttpStatusCode.PreconditionFailed,stale.StatusCode);
        using var otherTenant=await Send(HttpMethod.Post,reconcile,body,subject:"other",selected:other.ToString(),match:["\"v2\""],idempotencyKeys:[Guid.NewGuid().ToString("D")],scope:"integrations.install");Assert.Equal(HttpStatusCode.NotFound,otherTenant.StatusCode);
        Assert.Equal(1,await Count("integration.direct_action_reconciliation",tenant));
    }
    [Fact]
    public async Task ReconciliationRequiresExplicitAuthorizationAndPreconditions()
    {
        var path=$"/api/v1/integrations/actions/{Guid.NewGuid():D}/reconciliation";
        const string body="{\"outcome\":\"confirmed_success\",\"reason\":\"Verified independently\"}";
        using var noScope=await Send(HttpMethod.Post,path,body);Assert.Equal(HttpStatusCode.Forbidden,noScope.StatusCode);
        using var agent=await Send(HttpMethod.Post,path,body,subject:"agent",scope:"integrations.install");Assert.Equal(HttpStatusCode.Forbidden,agent.StatusCode);
        using var noMatch=await Send(HttpMethod.Post,path,body,scope:"integrations.install");Assert.Equal(HttpStatusCode.PreconditionRequired,noMatch.StatusCode);
        using var noKey=await Send(HttpMethod.Post,path,body,match:["\"v1\""],scope:"integrations.install");Assert.Equal(HttpStatusCode.BadRequest,noKey.StatusCode);
        using var missing=await Send(HttpMethod.Post,path,body,match:["\"v1\""],idempotencyKeys:[Guid.NewGuid().ToString("D")],scope:"integrations.install");Assert.Equal(HttpStatusCode.NotFound,missing.StatusCode);
    }
    [Theory]
    [InlineData(1,false)]
    [InlineData(5,false)]
    [InlineData(1,true)]
    public async Task ConfirmedNotAppliedCannotRescheduleWithoutOldPermitFence(int attempts,bool aged)
    {
        var action=Guid.NewGuid();var connection=Guid.NewGuid();
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();
            await using(var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){setting.Parameters.AddWithValue(tenant.ToString());await setting.ExecuteNonQueryAsync();}
            foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/receive','/email','{}','{}')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
            {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
            await using(var grant=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx)){grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(connection);grant.Parameters.AddWithValue(Guid.NewGuid());await grant.ExecuteNonQueryAsync();}
            await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c2VjcmV0')",c,tx)){foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
            for(var i=1;i<=attempts;i++) {await using var attempt=new NpgsqlCommand("INSERT INTO integration.direct_action_attempt(tenant_id,action_id,attempt,permit_id,created_at) VALUES($1,$2,$3,gen_random_uuid(),clock_timestamp()-make_interval(hours=>$4))",c,tx);attempt.Parameters.AddWithValue(tenant);attempt.Parameters.AddWithValue(action);attempt.Parameters.AddWithValue(i);attempt.Parameters.AddWithValue(aged?25:0);await attempt.ExecuteNonQueryAsync();}
            await using(var mark=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET state='outcome_unknown' WHERE tenant_id=$1 AND id=$2",c,tx)){mark.Parameters.AddWithValue(tenant);mark.Parameters.AddWithValue(action);await mark.ExecuteNonQueryAsync();}
            await tx.CommitAsync();
        }
        var path=$"/api/v1/integrations/actions/{action:D}";const string body="{\"outcome\":\"confirmed_not_applied\",\"reason\":\"Verified with receiver\"}";
        using var response=await Send(HttpMethod.Post,path+"/reconciliation",body,match:["\"v2\""],idempotencyKeys:[Guid.NewGuid().ToString("D")],scope:"integrations.install");
        await Problem(response,HttpStatusCode.Conflict,"ACTION_RECONCILIATION_FENCING_REQUIRED");
        using var read=await Send(HttpMethod.Get,path,scope:"integrations.install");Assert.Equal(HttpStatusCode.OK,read.StatusCode);using var json=JsonDocument.Parse(await read.Content.ReadAsStringAsync());Assert.Equal("outcome_unknown",json.RootElement.GetProperty("state").GetString());Assert.Equal(0,await Count("integration.direct_action_reconciliation",tenant));
    }
    [Theory]
    [InlineData(1,false)]
    [InlineData(5,false)]
    [InlineData(1,true)]
    public async Task ConfirmedNotAppliedForPermanentRequiresRemainingBudget(int attempts,bool aged)
    {
        var action=Guid.NewGuid();var connection=Guid.NewGuid();
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();
            await using(var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){setting.Parameters.AddWithValue(tenant.ToString());await setting.ExecuteNonQueryAsync();}
            foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,permanent_dedup_v1) VALUES($1,$2,1,'POST','/receive','/email','{}','{}',true)", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
            {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
            await using(var grant=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx)){grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(connection);grant.Parameters.AddWithValue(Guid.NewGuid());await grant.ExecuteNonQueryAsync();}
            await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c2VjcmV0')",c,tx)){foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
            for(var i=1;i<=attempts;i++) {await using var attempt=new NpgsqlCommand("INSERT INTO integration.direct_action_attempt(tenant_id,action_id,attempt,permit_id,created_at) VALUES($1,$2,$3,gen_random_uuid(),clock_timestamp()-make_interval(hours=>$4))",c,tx);attempt.Parameters.AddWithValue(tenant);attempt.Parameters.AddWithValue(action);attempt.Parameters.AddWithValue(i);attempt.Parameters.AddWithValue(aged?25:0);await attempt.ExecuteNonQueryAsync();}
            await using(var mark=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET state='outcome_unknown' WHERE tenant_id=$1 AND id=$2",c,tx)){mark.Parameters.AddWithValue(tenant);mark.Parameters.AddWithValue(action);await mark.ExecuteNonQueryAsync();}
            await tx.CommitAsync();
        }
        var path=$"/api/v1/integrations/actions/{action:D}";const string body="{\"outcome\":\"confirmed_not_applied\",\"reason\":\"Verified with receiver\"}";
        using var response=await Send(HttpMethod.Post,path+"/reconciliation",body,match:["\"v2\""],idempotencyKeys:[Guid.NewGuid().ToString("D")],scope:"integrations.install");
        if(attempts==1 && !aged)
        {
            Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());Assert.Equal("pending",json.RootElement.GetProperty("state").GetString());
            Assert.Equal(1,await Count("integration.direct_action_reconciliation",tenant));
        }
        else
        {
            await Problem(response,HttpStatusCode.Conflict,"ACTION_RETRY_BUDGET_EXHAUSTED");
            Assert.Equal(0,await Count("integration.direct_action_reconciliation",tenant));
        }
    }

    [Fact]
    public async Task PermanentReconciliationRacingOperatorsHasOneAuditedResult()
    {
        const int attempts=1; const bool aged=false;
        var action=Guid.NewGuid();var connection=Guid.NewGuid();
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();
            await using(var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){setting.Parameters.AddWithValue(tenant.ToString());await setting.ExecuteNonQueryAsync();}
            foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,permanent_dedup_v1) VALUES($1,$2,1,'POST','/receive','/email','{}','{}',true)", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
            {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
            await using(var grant=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx)){grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(connection);grant.Parameters.AddWithValue(Guid.NewGuid());await grant.ExecuteNonQueryAsync();}
            await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c2VjcmV0')",c,tx)){foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
            for(var i=1;i<=attempts;i++) {await using var attempt=new NpgsqlCommand("INSERT INTO integration.direct_action_attempt(tenant_id,action_id,attempt,permit_id,created_at) VALUES($1,$2,$3,gen_random_uuid(),clock_timestamp()-make_interval(hours=>$4))",c,tx);attempt.Parameters.AddWithValue(tenant);attempt.Parameters.AddWithValue(action);attempt.Parameters.AddWithValue(i);attempt.Parameters.AddWithValue(aged?25:0);await attempt.ExecuteNonQueryAsync();}
            await using(var mark=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET state='outcome_unknown' WHERE tenant_id=$1 AND id=$2",c,tx)){mark.Parameters.AddWithValue(tenant);mark.Parameters.AddWithValue(action);await mark.ExecuteNonQueryAsync();}
            await tx.CommitAsync();
        }
        var path=$"/api/v1/integrations/actions/{action:D}/reconciliation";
        const string body="{\"outcome\":\"confirmed_not_applied\",\"reason\":\"Verified with receiver\"}";
        var key1=Guid.NewGuid().ToString("D");var key2=Guid.NewGuid().ToString("D");
        var results=await Task.WhenAll(Send(HttpMethod.Post,path,body,match:["\"v2\""],idempotencyKeys:[key1],scope:"integrations.install"),Send(HttpMethod.Post,path,body,match:["\"v2\""],idempotencyKeys:[key2],scope:"integrations.install"));
        using var first=results[0];using var second=results[1];
        Assert.Equal(1,results.Count(r=>r.StatusCode==HttpStatusCode.OK));Assert.Equal(1,results.Count(r=>r.StatusCode==HttpStatusCode.PreconditionFailed));
        var winner=first.StatusCode==HttpStatusCode.OK?key1:key2;
        using var duplicate=await Send(HttpMethod.Post,path,body,match:["\"v2\""],idempotencyKeys:[winner],scope:"integrations.install");Assert.Equal(HttpStatusCode.OK,duplicate.StatusCode);
        Assert.Equal(1,await Count("integration.direct_action_reconciliation",tenant));
    }

    [Fact]
    public async Task PermanentReconciliationWaitsForCredentialRotationAndFailsClosed()
    {
        const int attempts=1; const bool aged=false;
        var action=Guid.NewGuid();var connection=Guid.NewGuid();
        await using(var c=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();
            await using(var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)){setting.Parameters.AddWithValue(tenant.ToString());await setting.ExecuteNonQueryAsync();}
            foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,permanent_dedup_v1) VALUES($1,$2,1,'POST','/receive','/email','{}','{}',true)", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
            {await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
            await using(var grant=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx)){grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(connection);grant.Parameters.AddWithValue(Guid.NewGuid());await grant.ExecuteNonQueryAsync();}
            await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c2VjcmV0')",c,tx)){foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
            for(var i=1;i<=attempts;i++) {await using var attempt=new NpgsqlCommand("INSERT INTO integration.direct_action_attempt(tenant_id,action_id,attempt,permit_id,created_at) VALUES($1,$2,$3,gen_random_uuid(),clock_timestamp()-make_interval(hours=>$4))",c,tx);attempt.Parameters.AddWithValue(tenant);attempt.Parameters.AddWithValue(action);attempt.Parameters.AddWithValue(i);attempt.Parameters.AddWithValue(aged?25:0);await attempt.ExecuteNonQueryAsync();}
            await using(var mark=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET state='outcome_unknown' WHERE tenant_id=$1 AND id=$2",c,tx)){mark.Parameters.AddWithValue(tenant);mark.Parameters.AddWithValue(action);await mark.ExecuteNonQueryAsync();}
            await tx.CommitAsync();
        }
        await using var blocker=new NpgsqlConnection(db.MigrationConnectionString);await blocker.OpenAsync();await using var rotationTx=await blocker.BeginTransactionAsync();
        await using(var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",blocker,rotationTx)){setting.Parameters.AddWithValue(tenant.ToString());await setting.ExecuteNonQueryAsync();}
        foreach(var sql in new[]{"SELECT version FROM integration.direct_connections WHERE tenant_id=$1 AND id=$2 FOR UPDATE", "INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) SELECT tenant_id,connection_id,reference_id,gen_random_uuid(),'fixture','fixture',slot,decode(repeat('00',32),'hex'),1,'published' FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2 AND slot='outbound-api-key'", "UPDATE integration.direct_credential_bindings SET status='revoked' WHERE tenant_id=$1 AND connection_id=$2 AND slot='outbound-api-key'", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',2,gen_random_uuid(),'active')", "UPDATE integration.direct_connections SET version=version+1 WHERE tenant_id=$1 AND id=$2"})
        {await using var cmd=new NpgsqlCommand(sql,blocker,rotationTx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
        var path=$"/api/v1/integrations/actions/{action:D}/reconciliation";
        var pending=Send(HttpMethod.Post,path,"{\"outcome\":\"confirmed_not_applied\",\"reason\":\"Verified\"}",match:["\"v2\""],idempotencyKeys:[Guid.NewGuid().ToString("D")],scope:"integrations.install");
        await using var observer=new NpgsqlConnection(db.AdminConnectionString);await observer.OpenAsync();var until=DateTime.UtcNow.AddSeconds(10);var blocked=false;
        while(DateTime.UtcNow<until) {await using var q=new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE wait_event_type='Lock' AND $1=ANY(pg_blocking_pids(pid)))",observer);q.Parameters.AddWithValue(blocker.ProcessID);if((bool)(await q.ExecuteScalarAsync())!){blocked=true;break;}Assert.False(pending.IsCompleted);await Task.Delay(20);}
        Assert.True(blocked);await rotationTx.CommitAsync();
        using var response=await pending;await Problem(response,HttpStatusCode.Conflict,"CONNECTION_INACTIVE");
        Assert.Equal(0,await Count("integration.direct_action_reconciliation",tenant));
    }

}
