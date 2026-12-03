using Npgsql;
using Xunit;

namespace Integration;

public sealed class DirectActionSecurityStorageTests() : DefinitionEndpointFixture(durableCommits: true)
{
    private async Task<(Guid connection, Guid action)> Seed()
    {
        var connection=Guid.NewGuid(); var action=Guid.NewGuid();
        await using var c=new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using var tx=await c.BeginTransactionAsync(); await Tenant(c,tx,tenant);
        var statements = new [] {
            "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'synthetic','https://example.test','active')",
            "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/receive','/email','{}','{}')",
            "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')"
        };
        foreach(var sql in statements) { await using var cmd=new NpgsqlCommand(sql,c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(Guid.NewGuid());await cmd.ExecuteNonQueryAsync(); }
        await using(var cmd=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",c,tx))
        {foreach(var value in new object[]{tenant,connection,Guid.NewGuid(),action,new byte[32]})cmd.Parameters.AddWithValue(value); Assert.Equal("created",await cmd.ExecuteScalarAsync());}
        await tx.CommitAsync();return(connection,action);
    }
    private static async Task Tenant(NpgsqlConnection c,NpgsqlTransaction tx,Guid id)
    {await using var cmd=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx);cmd.Parameters.AddWithValue(id.ToString());await cmd.ExecuteNonQueryAsync();}
    private async Task<Guid> Claim(Guid id)
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);
        await using var cmd=new NpgsqlCommand("SELECT lease_token FROM platform.claim_direct_action($1,'fixture',30)",c,tx);cmd.Parameters.AddWithValue(tenant);
        var result=await cmd.ExecuteScalarAsync();Assert.IsType<Guid>(result);await tx.CommitAsync();return (Guid)result!;
    }
    private async Task<string> Permit(Guid action, Guid lease, Guid tenantId)
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenantId);
        await using var cmd=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action($1,$2,$3)",c,tx);foreach(var value in new[]{tenantId,action,lease})cmd.Parameters.AddWithValue(value);
        var status=(string)(await cmd.ExecuteScalarAsync())!;await tx.CommitAsync();return status;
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
        var (_,action)=await Seed();var lease=await Claim(action);
        Assert.Equal("permitted",await Permit(action,lease,tenant));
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
        Assert.Equal(1,await Count("integration.direct_action_attempt",tenant));
    }
    [Fact] public async Task WrongTenantCannotPermit()
    {
        var (_,action)=await Seed();var lease=await Claim(action);
        Assert.Equal("unavailable",await Permit(action,lease,other));Assert.Equal(0,await Count("integration.direct_action_attempt",tenant));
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
        await using var blocked=new NpgsqlConnection(db.MigrationConnectionString);await blocked.OpenAsync();await using var blockedTx=await blocked.BeginTransactionAsync();await Tenant(blocked,blockedTx,tenant);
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

    [Fact] public async Task DispatcherClaimsTenantWorkWithToken()
    {
        var (_,action)=await Seed();await using var source=NpgsqlDataSource.Create(db.MigrationConnectionString);
        var dispatcher=new Platform.Infrastructure.Integrations.DirectActionDispatcher(source);
        var claim=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(30),default);
        Assert.NotNull(claim);Assert.Equal(action,claim.ActionId);Assert.NotEqual(Guid.Empty,claim.LeaseToken);
        Assert.Null(await dispatcher.ClaimAsync(other,"fixture",TimeSpan.FromSeconds(30),default));
    }

}
