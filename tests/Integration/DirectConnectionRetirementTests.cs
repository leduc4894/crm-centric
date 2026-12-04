using Integration.Fixtures;
using System.Net;
using System.Text.Json;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectConnectionRetirementTests() : DefinitionEndpointFixture(durableCommits: true, enableDirectConnectionLifecycle: true)
{
    private const string Scope = "integrations.install";
    private const string BasePath = "/api/v1/integrations/connections";

    [Fact]
    public async Task Retirement_requires_admin_and_strong_version_and_is_permanent()
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"Fixture\",\"baseUrl\":\"https://fixture.example.test\"}", scope: Scope);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        var path = $"{BasePath}/{id:D}";
        using var before = await Send(HttpMethod.Get, path + "/retirement", scope: Scope);
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        using (var status = JsonDocument.Parse(await before.Content.ReadAsStringAsync()))
            Assert.Equal(JsonValueKind.Null, status.RootElement.GetProperty("retiredAt").ValueKind);
        using var missing = await Send(HttpMethod.Post, path + "/retire", scope: Scope);
        await Problem(missing, HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED");
        using var denied = await Send(HttpMethod.Post, path + "/retire", subject: "agent", match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var foreign = await Send(HttpMethod.Post, path + "/retire", subject: "other", selected: other.ToString(), match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using var retired = await Send(HttpMethod.Post, path + "/retire", match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.OK, retired.StatusCode);
        Assert.Equal("\"v2\"", retired.Headers.ETag?.ToString());
        using var receipt = JsonDocument.Parse(await retired.Content.ReadAsStringAsync());
        Assert.Equal(id, receipt.RootElement.GetProperty("connectionId").GetGuid());
        Assert.Equal(JsonValueKind.String, receipt.RootElement.GetProperty("retiredAt").ValueKind);
        using var stale = await Send(HttpMethod.Post, path + "/retire", match: ["\"v1\""], scope: Scope);
        await Problem(stale, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
        using var retry = await Send(HttpMethod.Post, path + "/retire", match: ["\"v2\""], scope: Scope);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(await retired.Content.ReadAsStringAsync(), await retry.Content.ReadAsStringAsync());
        using var legacy = await Send(HttpMethod.Get, path, scope: Scope);
        using (var oldJson = JsonDocument.Parse(await legacy.Content.ReadAsStringAsync()))
            Assert.Equal("disabled", oldJson.RootElement.GetProperty("state").GetString());
        using var activation = await Send(HttpMethod.Post, path + "/activate", match: ["\"v2\""], scope: Scope);
        Assert.Equal(HttpStatusCode.Conflict, activation.StatusCode);
    }
    [Fact]
    public async Task Retired_catalog_mutation_returns_a_safe_conflict()
    {
        using var created=await Send(HttpMethod.Post,BasePath,"{\"name\":\"Catalog\",\"baseUrl\":\"https://fixture.example.test\"}",scope:Scope);
        using var json=JsonDocument.Parse(await created.Content.ReadAsStringAsync());var id=json.RootElement.GetProperty("id").GetGuid();var path=$"{BasePath}/{id:D}";
        using var retired=await Send(HttpMethod.Post,path+"/retire",match:["\"v1\""],scope:Scope);Assert.Equal(HttpStatusCode.OK,retired.StatusCode);
        using var events=await Send(HttpMethod.Put,path+"/event-catalog/1","{\"source\":\"lms\",\"type\":\"registered\",\"schemaVersion\":1,\"emailPointer\":\"/email\",\"dataSchema\":{\"type\":\"object\"}}",match:["\"v2\""],scope:Scope);
        await Problem(events,HttpStatusCode.Conflict,"DIRECT_CONNECTION_STATE_CONFLICT");
        using var actions=await Send(HttpMethod.Put,path+"/action-catalog/1","{\"method\":\"POST\",\"path\":\"/api/enroll\",\"schemaVersion\":1,\"emailPointer\":\"/email\",\"inputSchema\":{\"type\":\"object\"},\"outputSchema\":{\"type\":\"object\"}}",match:["\"v2\""],scope:Scope);
        await Problem(actions,HttpStatusCode.Conflict,"DIRECT_CONNECTION_STATE_CONFLICT");
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();
        await Sql(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        var error=await Assert.ThrowsAsync<PostgresException>(()=>Sql(c,tx,"INSERT INTO integration.direct_event_subscriptions(tenant_id,connection_id,schema_version,workflow_id,workflow_version) VALUES($1,$2,1,$3,1)",tenant,id,Guid.NewGuid()));
        Assert.Equal("DIRECT_CONNECTION_RETIRED",error.MessageText);
    }

    [Fact]
    public async Task Open_work_blocks_retirement_but_no_subscription_is_preserved()
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"Fixture\",\"baseUrl\":\"https://fixture.example.test\"}", scope: Scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid(); var inbox = Guid.NewGuid(); var flow = Guid.NewGuid();
        await using var c = new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using (var tx = await c.BeginTransactionAsync())
        {
            await Sql(c, tx, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
            await Sql(c, tx, "INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision,delivery_status,legal_hold) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1,'no_subscription',true)", tenant,inbox,id,new byte[32],new byte[32]);
            await Sql(c, tx, "INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)", tenant,inbox,flow);
            foreach (var slot in new[] { "inbound-hmac", "outbound-api-key" })
            {
                var op=Guid.NewGuid();
                await Sql(c,tx,"INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,$4,$5,'owner',$6,$7,1,'published')",tenant,id,op,Guid.NewGuid(),Issuer,slot,new byte[32]);
                await Sql(c,tx,"INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,$3,1,$4,'active')",tenant,id,slot,op);
            }
            await tx.CommitAsync();
        }
        var path = $"{BasePath}/{id:D}";
        using var blocked = await Send(HttpMethod.Post, path + "/retire", match: ["\"v1\""], scope: Scope);
        await Problem(blocked, HttpStatusCode.Conflict, "DIRECT_CONNECTION_WORK_PENDING");
        await using (var tx = await c.BeginTransactionAsync())
        {
            await Sql(c, tx, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
            Assert.Equal(2L,await Sql(c,tx,"SELECT count(*) FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2 AND status='active'",tenant,id));
            await Sql(c, tx, "UPDATE integration.direct_event_work SET state='leased',lease_token=$3,lease_worker='test',lease_until=clock_timestamp()+interval '1 minute' WHERE tenant_id=$1 AND inbox_id=$2", tenant,inbox,Guid.NewGuid());
            await tx.CommitAsync();
        }
        using var leased = await Send(HttpMethod.Post, path + "/retire", match: ["\"v1\""], scope: Scope);
        await Problem(leased, HttpStatusCode.Conflict, "DIRECT_CONNECTION_WORK_PENDING");
        await using (var tx = await c.BeginTransactionAsync())
        {
            await Sql(c, tx, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
            await Sql(c, tx, "DELETE FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2", tenant,inbox);
            await tx.CommitAsync();
        }
        using var retired = await Send(HttpMethod.Post, path + "/retire", match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.OK, retired.StatusCode);
        await using (var tx = await c.BeginTransactionAsync())
        {
            await Sql(c, tx, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
            Assert.Equal(2L,await Sql(c,tx,"SELECT count(*) FROM integration.direct_credential_bindings WHERE tenant_id=$1 AND connection_id=$2 AND status='revoked' AND reference_id IS NULL AND retired_reference_id IS NOT NULL",tenant,id));
            Assert.Equal(1L, await Sql(c, tx, "SELECT count(*) FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2 AND delivery_status='no_subscription' AND legal_hold AND ciphertext='vault:v1:synthetic' AND octet_length(identity_digest)=32", tenant,inbox));
            var error = await Assert.ThrowsAsync<PostgresException>(() => Sql(c, tx, "INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)", tenant,inbox,flow));
            Assert.Equal("DIRECT_CONNECTION_RETIRED", error.MessageText);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Work_insertion_and_retirement_are_serialized(bool insertFirst)
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"Race\",\"baseUrl\":\"https://fixture.example.test\"}", scope: Scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid(); var inbox = Guid.NewGuid(); var flow = Guid.NewGuid();
        await using var setup = new NpgsqlConnection(db.MigrationConnectionString); await setup.OpenAsync();
        await using (var tx = await setup.BeginTransactionAsync())
        {
            await Sql(setup, tx, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
            await Sql(setup, tx, "INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision,delivery_status) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1,'no_subscription')",tenant,inbox,id,new byte[32],new byte[32]);
            await tx.CommitAsync();
        }
        await using var a = new NpgsqlConnection(db.MigrationConnectionString); await a.OpenAsync();
        await using var b = new NpgsqlConnection(db.MigrationConnectionString); await b.OpenAsync();
        await using var first = await a.BeginTransactionAsync(); await using var second = await b.BeginTransactionAsync();
        await Sql(a, first, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        await Sql(b, second, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        const string insert = "INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)";
        const string retire = "SELECT status FROM platform.retire_direct_connection($1,$2,1,$3,'owner','race')";
        if (insertFirst)
        {
            await Sql(a, first, insert, tenant,inbox,flow);
            var waiting = Sql(b, second, retire,tenant,id,Issuer);
            await WaitForLock(setup, b.ProcessID);
            await first.CommitAsync();
            Assert.Equal("work_pending", await waiting);
            await second.CommitAsync();
        }
        else
        {
            Assert.Equal("retired", await Sql(a, first, retire,tenant,id,Issuer));
            var waiting = Sql(b, second, insert,tenant,inbox,flow);
            await WaitForLock(setup, b.ProcessID);
            await first.CommitAsync();
            var error = await Assert.ThrowsAsync<PostgresException>(async () => await waiting);
            Assert.Equal("DIRECT_CONNECTION_RETIRED", error.MessageText);
            await second.RollbackAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Credential_reservation_and_retirement_are_serialized(bool reserveFirst)
    {
        using var created=await Send(HttpMethod.Post,BasePath,"{\"name\":\"Credential race\",\"baseUrl\":\"https://fixture.example.test\"}",scope:Scope);
        using var json=JsonDocument.Parse(await created.Content.ReadAsStringAsync());var id=json.RootElement.GetProperty("id").GetGuid();
        await using var a=new NpgsqlConnection(db.MigrationConnectionString); await a.OpenAsync();
        await using var b=new NpgsqlConnection(db.MigrationConnectionString); await b.OpenAsync();
        await using var observer=new NpgsqlConnection(db.MigrationConnectionString); await observer.OpenAsync();
        await using var first=await a.BeginTransactionAsync(); await using var second=await b.BeginTransactionAsync();
        await Sql(a,first,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        await Sql(b,second,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
        const string reserve="INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,$4,$5,'owner','inbound-hmac',$6,1,'reserved')";
        const string retire="SELECT status FROM platform.retire_direct_connection($1,$2,1,$3,'owner','race')";
        object[] args=[tenant,id,Guid.NewGuid(),Guid.NewGuid(),Issuer,new byte[32]];
        if (reserveFirst)
        {
            await Sql(a,first,reserve,args); var waiting=Sql(b,second,retire,tenant,id,Issuer);
            await WaitForLock(observer,b.ProcessID);await first.CommitAsync();
            Assert.Equal("cleanup_pending",await waiting);await second.CommitAsync();
        }
        else
        {
            Assert.Equal("retired",await Sql(a,first,retire,tenant,id,Issuer));var waiting=Sql(b,second,reserve,args);
            await WaitForLock(observer,b.ProcessID);await first.CommitAsync();
            var error=await Assert.ThrowsAsync<PostgresException>(async()=>await waiting);
            Assert.Equal("DIRECT_CONNECTION_RETIRED",error.MessageText);await second.RollbackAsync();
        }
    }

    [Fact]
    public async Task Failed_audit_rolls_back_retirement()
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"Audit\",\"baseUrl\":\"https://fixture.example.test\"}", scope: Scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync()); var id = json.RootElement.GetProperty("id").GetGuid();
        await using var c = new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using (var cmd = new NpgsqlCommand("ALTER TABLE audit.entries ADD CONSTRAINT test_retirement_audit_failure CHECK(action <> 'connection.retired')", c)) await cmd.ExecuteNonQueryAsync();
        using var failed = await Send(HttpMethod.Post, $"{BasePath}/{id:D}/retire", match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        using var status = await Send(HttpMethod.Get, $"{BasePath}/{id:D}/retirement", scope: Scope);
        using var body = JsonDocument.Parse(await status.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("retiredAt").ValueKind);
        Assert.Equal(1, body.RootElement.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task Historical_retirement_keeps_held_tombstone_and_blocks_marker_changes()
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"Historical\",\"baseUrl\":\"https://fixture.example.test\"}", scope: Scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync()); var id = json.RootElement.GetProperty("id").GetGuid(); var inbox = Guid.NewGuid();
        await using var c = new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using (var tx = await c.BeginTransactionAsync())
        {
            await Sql(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            await Sql(c,tx,"INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision,delivery_status,legal_hold) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1,'no_subscription',true)",tenant,inbox,id,new byte[32],new byte[32]);
            // Test-only owner fixture; production API accepts no timestamp.
            await Sql(c,tx,"UPDATE integration.direct_connections SET state='disabled',retired_at=clock_timestamp()-interval '91 days' WHERE tenant_id=$1 AND id=$2",tenant,id);
            await tx.CommitAsync();
        }
        await using (var tx = await c.BeginTransactionAsync())
        {
            await Sql(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            Assert.Equal(1L,await Sql(c,tx,"SELECT count(*) FROM integration.direct_event_inbox i JOIN integration.direct_connections d ON (d.tenant_id,d.id)=(i.tenant_id,i.connection_id) WHERE i.tenant_id=$1 AND i.id=$2 AND d.retired_at<=clock_timestamp()-interval '90 days' AND i.legal_hold AND i.ciphertext='vault:v1:synthetic' AND octet_length(i.identity_digest)=32",tenant,inbox));
            var error=await Assert.ThrowsAsync<PostgresException>(()=>Sql(c,tx,"UPDATE integration.direct_connections SET retired_at=NULL WHERE tenant_id=$1 AND id=$2",tenant,id));
            Assert.Equal("DIRECT_CONNECTION_RETIRED",error.MessageText);
        }
    }

    [Theory]
    [InlineData("reserved")]
    [InlineData("retry_required")]
    [InlineData("published")]
    public async Task Unresolved_credential_operations_fail_closed(string state)
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"Pending\",\"baseUrl\":\"https://fixture.example.test\"}", scope: Scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync()); var id = json.RootElement.GetProperty("id").GetGuid();
        await using var c = new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using (var tx = await c.BeginTransactionAsync())
        {
            await Sql(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            await Sql(c,tx,"INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,$4,$5,'owner','inbound-hmac',$6,1,$7)",tenant,id,Guid.NewGuid(),Guid.NewGuid(),Issuer,new byte[32],state);
            await tx.CommitAsync();
        }
        using var response=await Send(HttpMethod.Post,$"{BasePath}/{id:D}/retire",match:["\"v1\""],scope:Scope);
        await Problem(response,HttpStatusCode.Conflict,"DIRECT_CONNECTION_OPERATIONS_PENDING");
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("revoked")]
    public async Task Terminal_credential_operations_do_not_prevent_retirement(string state)
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"Terminal\",\"baseUrl\":\"https://fixture.example.test\"}", scope: Scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync()); var id = json.RootElement.GetProperty("id").GetGuid();
        await using var c = new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using (var tx = await c.BeginTransactionAsync())
        {
            await Sql(c,tx,"SELECT set_config('crm.tenant_id',$1,true)",tenant.ToString());
            await Sql(c,tx,"INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,$4,$5,'owner','inbound-hmac',$6,1,$7)",tenant,id,Guid.NewGuid(),Guid.NewGuid(),Issuer,new byte[32],state);
            await tx.CommitAsync();
        }
        using var response=await Send(HttpMethod.Post,$"{BasePath}/{id:D}/retire",match:["\"v1\""],scope:Scope);
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);
    }

    private static async Task WaitForLock(NpgsqlConnection observer, int pid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            await using var cmd = new NpgsqlCommand("SELECT cardinality(pg_blocking_pids($1)) > 0", observer); cmd.Parameters.AddWithValue(pid);
            if ((bool)(await cmd.ExecuteScalarAsync())!) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("The expected PostgreSQL lock wait was not observed.");
    }

    private static async Task<object?> Sql(NpgsqlConnection c, NpgsqlTransaction tx, string statement, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(statement, c, tx);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return await cmd.ExecuteScalarAsync();
    }
}

public sealed class DirectConnectionRetirementHistoricalTests() : DefinitionEndpointFixture(durableCommits: true, enableDirectConnectionLifecycle: true, initialMigration: "20261201082000_DirectConnectionRetirement")
{
    private const string Scope = "integrations.install";
    private const string BasePath = "/api/v1/integrations/connections";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Downgrade_refuses_to_lose_retirement_evidence(bool hasRetirement)
    {
        await using (var grantConnection = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await grantConnection.OpenAsync();
            await PostgresFixture.ExecuteAsync(grantConnection, $"GRANT EXECUTE ON FUNCTION platform.read_direct_connection_retirement(uuid,uuid,text,text), platform.retire_direct_connection(uuid,uuid,bigint,text,text,text) TO {PostgresFixture.Quote(db.ApplicationRole)}");
        }
        Guid? retiredId = null;
        if (hasRetirement)
        {
            using var created=await Send(HttpMethod.Post,BasePath,"{\"name\":\"Downgrade\",\"baseUrl\":\"https://fixture.example.test\"}",scope:Scope);
            using var json=JsonDocument.Parse(await created.Content.ReadAsStringAsync()); var id=json.RootElement.GetProperty("id").GetGuid(); retiredId = id;
            using var retired=await Send(HttpMethod.Post,$"{BasePath}/{id:D}/retire",match:["\"v1\""],scope:Scope);
            Assert.Equal(HttpStatusCode.OK,retired.StatusCode);
        }
        await using var c=new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using var context=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        var migrator=context.GetService<IMigrator>();
        if (hasRetirement)
        {
            var error=await Assert.ThrowsAsync<PostgresException>(()=>migrator.MigrateAsync("20261201081000_DirectInboxIsolationFence"));
            Assert.Equal("DIRECT_RETIREMENT_ROLLBACK_UNSAFE",error.MessageText);
            await using var check = new NpgsqlCommand("""
                SELECT set_config('crm.tenant_id',$1,false);
                """, c);
            check.Parameters.AddWithValue(tenant.ToString());
            await check.ExecuteNonQueryAsync();
            await using var evidence = new NpgsqlCommand("SELECT EXISTS(SELECT FROM integration.direct_connections WHERE tenant_id=$1 AND id=$2 AND retired_at IS NOT NULL)",c);
            evidence.Parameters.AddWithValue(tenant);
            evidence.Parameters.AddWithValue(retiredId!.Value);
            Assert.Equal(true,await evidence.ExecuteScalarAsync());
            await using var audit = new NpgsqlCommand("SELECT EXISTS(SELECT FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='connection.retired')",c);
            audit.Parameters.AddWithValue(tenant);
            audit.Parameters.AddWithValue(retiredId.Value);
            Assert.Equal(true,await audit.ExecuteScalarAsync());
        }
        else
        {
            await migrator.MigrateAsync("20261201081000_DirectInboxIsolationFence");
            await using var check = new NpgsqlCommand("SELECT NOT EXISTS(SELECT FROM information_schema.columns WHERE table_schema='integration' AND table_name='direct_connections' AND column_name='retired_at')",c);
            Assert.Equal(true,await check.ExecuteScalarAsync());
        }
    }

}
