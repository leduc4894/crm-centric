using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class DirectActionDeliveryApiTests() : DefinitionEndpointFixture(durableCommits: true, enableDirectConnectionLifecycle: true)
{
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
        var action=Guid.NewGuid();var connection=Guid.NewGuid();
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
            await tx.CommitAsync();
        }
        var path=$"/api/v1/integrations/actions/{action:D}";
        using var read=await Send(HttpMethod.Get,path,scope:"integrations.install");Assert.Equal(HttpStatusCode.OK,read.StatusCode);
        Assert.Equal("no-store",read.Headers.CacheControl?.ToString());Assert.Equal("\"v1\"",read.Headers.ETag?.ToString());
        using var json=JsonDocument.Parse(await read.Content.ReadAsStringAsync());var root=json.RootElement;
        Assert.Equal(action,root.GetProperty("actionId").GetGuid());Assert.Equal("pending",root.GetProperty("state").GetString());
        Assert.Equal(5,root.EnumerateObject().Count());Assert.False(root.TryGetProperty("ciphertext",out _));
        using var foreign=await Send(HttpMethod.Get,path,subject:"other",selected:other.ToString(),scope:"integrations.install");Assert.Equal(HttpStatusCode.NotFound,foreign.StatusCode);
    }
}
