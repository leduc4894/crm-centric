using System.Net;
using System.Text.Json;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectCredentialTests() : DefinitionEndpointFixture(durableCommits: true)
{
    private const string Path = "/api/v1/integrations/connections";
    private const string Scope = "integrations.install";
    private const string Body = """{"name":"Trading","baseUrl":"https://api.example.test"}""";

    private async Task<Guid> CreateDraft(string subject = "owner", Guid? selected = null)
    {
        using var response = await Send(HttpMethod.Post, Path, Body, subject, selected?.ToString(), scope: Scope);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task DisconnectedProbeLeaseCannotBeUsedForDispatch()
    {
        var lease=await DirectProbeLease.AcquireAsync(db.ApplicationConnectionString,tenant,Guid.NewGuid(),default);
        try
        {
            await lease.EnsureActiveAsync(default);
            await using var admin=new NpgsqlConnection(db.AdminConnectionString); await admin.OpenAsync();
            await using var terminate=new NpgsqlCommand("SELECT count(*) FROM (SELECT pg_catalog.pg_terminate_backend(a.pid) FROM pg_catalog.pg_locks l JOIN pg_catalog.pg_stat_activity a ON a.pid=l.pid WHERE l.locktype='advisory' AND l.mode='ShareLock' AND l.granted AND a.usename=$1 AND a.xact_start IS NULL) x",admin);
            terminate.Parameters.AddWithValue(db.ApplicationRole); Assert.Equal(1L,await terminate.ExecuteScalarAsync());
            var error=await Record.ExceptionAsync(()=>lease.EnsureActiveAsync(default));
            Assert.True(error is NpgsqlException or InvalidOperationException);
        }
        finally { try { await lease.DisposeAsync(); } catch (NpgsqlException) { } catch (InvalidOperationException) { } }
    }

    [Fact]
    public async Task RevocationWaitsForStartedDirectProbeLease()
    {
        var id=await CreateDraft(); var reserved=await Reserve(tenant,id,"owner","outbound-api-key",Guid.NewGuid(),new byte[32]);
        await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync(); await using var tx=await owner.BeginTransactionAsync();
            await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
            await using (var publish=new NpgsqlCommand("UPDATE integration.direct_credential_operations SET state='published' WHERE tenant_id=$1 AND id=$2",owner,tx))
            { publish.Parameters.AddWithValue(tenant); publish.Parameters.AddWithValue(reserved.Operation!.Value); await publish.ExecuteNonQueryAsync(); }
            await using var seed=new NpgsqlCommand("INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')",owner,tx);
            seed.Parameters.AddWithValue(tenant); seed.Parameters.AddWithValue(id); seed.Parameters.AddWithValue(reserved.Operation!.Value); await seed.ExecuteNonQueryAsync(); await tx.CommitAsync();
        }
        await using var lease=await DirectProbeLease.AcquireAsync(db.ApplicationConnectionString,tenant,id,default);
        await using (var observer=new NpgsqlConnection(db.AdminConnectionString))
        {
            await observer.OpenAsync();
            await using var check=new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_catalog.pg_locks l JOIN pg_catalog.pg_stat_activity a ON a.pid=l.pid WHERE l.locktype='advisory' AND l.mode='ShareLock' AND l.granted AND a.usename=$1 AND a.xact_start IS NULL)",observer);
            check.Parameters.AddWithValue(db.ApplicationRole); Assert.True((bool)(await check.ExecuteScalarAsync())!);
        }
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Revoke()
        {
            await using var c=new NpgsqlConnection(db.ApplicationConnectionString); await c.OpenAsync(); await using var tx=await c.BeginTransactionAsync();
            await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
            await using var cmd=new NpgsqlCommand("SELECT status FROM platform.revoke_direct_credential($1,$2,$3,$4,$5,$6,$7,$8)",c,tx);
            foreach(object value in new object[]{tenant,id,"outbound-api-key",Guid.NewGuid(),1L,Issuer,"owner",Guid.NewGuid().ToString()}) cmd.Parameters.Add(new NpgsqlParameter{Value=value});
            started.SetResult(); var status=(string)(await cmd.ExecuteScalarAsync())!; await tx.CommitAsync(); return status;
        }
        var pending=Revoke();
        try { await started.Task.WaitAsync(TimeSpan.FromSeconds(10)); await Task.Delay(500); if (pending.IsCompleted) Assert.Equal("revoked",await pending); Assert.False(pending.IsCompleted); }
        finally
        {
            await lease.DisposeAsync();
        }
        Assert.Equal("revoked",await pending.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task TestRateLimitIsSharedAcrossConcurrentRequestsAndScopedToConnection()
    {
        var first=await CreateDraft(); var second=await CreateDraft();
        async Task<bool> Admit(Guid connection,Guid? selected=null,string subject="owner")
        {
            await using var c=new NpgsqlConnection(db.ApplicationConnectionString); await c.OpenAsync(); await using var tx=await c.BeginTransactionAsync();
            await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)) { set.Parameters.AddWithValue((selected??tenant).ToString()); await set.ExecuteNonQueryAsync(); }
            await using var cmd=new NpgsqlCommand("SELECT platform.admit_direct_credential_test($1,$2,$3,$4)",c,tx);
            foreach(object value in new object[]{selected??tenant,connection,Issuer,subject}) cmd.Parameters.Add(new NpgsqlParameter{Value=value});
            var result=(bool)(await cmd.ExecuteScalarAsync())!; await tx.CommitAsync(); return result;
        }
        var firstResults=await Task.WhenAll(Enumerable.Range(0,10).Select(_=>Admit(first)));
        Assert.Equal(5,firstResults.Count(x=>x));
        Assert.True(await Admit(second));
        Assert.False(await Admit(first,other,"other"));
        await Assert.ThrowsAsync<PostgresException>(()=>Admit(second,subject:"agent"));
        var extra = new List<Guid>();
        for (var i=0;i<4;i++) extra.Add(await CreateDraft());
        var acrossConnections = new List<bool>();
        foreach (var connection in extra)
            for (var i=0;i<5;i++) acrossConnections.Add(await Admit(connection));
        Assert.Equal(19,acrossConnections.Count(x=>x));
    }

    [Fact]
    public async Task TestReaderOnlyReturnsPublishedActiveBindingForCurrentTenantAdminAndVersion()
    {
        var id = await CreateDraft(); var request = Guid.NewGuid(); var digest = Enumerable.Repeat((byte)7,32).ToArray();
        var reservation = await Reserve(tenant,id,"owner","inbound-hmac",request,digest);
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync(); await using var tx=await owner.BeginTransactionAsync();
            await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
            await using (var publish=new NpgsqlCommand("UPDATE integration.direct_credential_operations SET state='published' WHERE tenant_id=$1 AND id=$2",owner,tx))
            { publish.Parameters.AddWithValue(tenant); publish.Parameters.AddWithValue(reservation.Operation!.Value); await publish.ExecuteNonQueryAsync(); }
            await using var seed=new NpgsqlCommand("INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,'key-1','active')",owner,tx);
            seed.Parameters.AddWithValue(tenant); seed.Parameters.AddWithValue(id); seed.Parameters.AddWithValue(reservation.Operation!.Value);
            await seed.ExecuteNonQueryAsync(); await tx.CommitAsync();
        }
        async Task<(Guid,Guid,byte[])? > Read(Guid selected,string subject,long version,string slot)
        {
            await using var dbconn=new NpgsqlConnection(db.ApplicationConnectionString); await dbconn.OpenAsync(); await using var tx=await dbconn.BeginTransactionAsync();
            await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",dbconn,tx)) { set.Parameters.AddWithValue(selected.ToString()); await set.ExecuteNonQueryAsync(); }
            await using var cmd=new NpgsqlCommand("SELECT operation_id,request_id,fingerprint FROM platform.read_direct_credential_test($1,$2,$3,$4,$5,$6)",dbconn,tx);
            foreach(object value in new object[]{selected,id,slot,version,Issuer,subject}) cmd.Parameters.Add(new NpgsqlParameter{Value=value});
            await using var row=await cmd.ExecuteReaderAsync(); if (!await row.ReadAsync()) return null;
            return (row.GetGuid(0),row.GetGuid(1),row.GetFieldValue<byte[]>(2));
        }
        var found=await Read(tenant,"owner",1,"inbound-hmac"); Assert.NotNull(found);
        Assert.Equal(reservation.Operation,found.Value.Item1); Assert.Equal(request,found.Value.Item2); Assert.Equal(digest,found.Value.Item3);
        Assert.Null(await Read(other,"other",1,"inbound-hmac")); Assert.Null(await Read(tenant,"owner",2,"inbound-hmac"));
        Assert.Null(await Read(tenant,"owner",1,"outbound-api-key"));
        await Assert.ThrowsAsync<PostgresException>(()=>Read(tenant,"agent",1,"inbound-hmac"));
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync(); await using var tx=await owner.BeginTransactionAsync();
            await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
            await using var revoke=new NpgsqlCommand("UPDATE integration.direct_credential_bindings SET status='revoked' WHERE tenant_id=$1 AND connection_id=$2",owner,tx);
            revoke.Parameters.AddWithValue(tenant); revoke.Parameters.AddWithValue(id); await revoke.ExecuteNonQueryAsync(); await tx.CommitAsync();
        }
        Assert.Null(await Read(tenant,"owner",1,"inbound-hmac"));
    }

    private async Task<(string Status, Guid? Operation)> Reserve(Guid t, Guid connection, string subject, string slot,
        Guid operation, byte[] fingerprint, long expected = 1)
    {
        await using var c = new NpgsqlConnection(db.ApplicationConnectionString);
        await c.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", c, tx))
        { set.Parameters.AddWithValue(t.ToString()); await set.ExecuteNonQueryAsync(); }
        await using var cmd = new NpgsqlCommand("SELECT status,operation_id FROM platform.reserve_direct_credential($1,$2,$3,$4,$5,$6,$7,$8,$9)", c, tx);
        foreach (object value in new object[] { t, connection, slot, operation, fingerprint, expected, Issuer, subject, Guid.NewGuid().ToString() })
            cmd.Parameters.Add(new NpgsqlParameter { Value = value });
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var result = (reader.GetString(0), reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1));
        await reader.DisposeAsync();
        await tx.CommitAsync();
        return result;
    }

    [Fact]
    public async Task ReservationIsTenantAdminScopedIdempotentAndAudited()
    {
        var id = await CreateDraft(); var op = Guid.NewGuid(); var digest = new byte[32];
        var created = await Reserve(tenant, id, "owner", "inbound-hmac", op, digest);
        Assert.Equal("reserved", created.Status);
        Assert.NotNull(created.Operation);
        Assert.Equal(created, await Reserve(tenant, id, "owner", "inbound-hmac", op, digest, 99));
        Assert.Equal(("conflict", (Guid?)null), await Reserve(tenant, id, "owner", "inbound-hmac", op, Enumerable.Repeat((byte)1, 32).ToArray()));
        Assert.Equal(("not_found", (Guid?)null), await Reserve(other, id, "other", "inbound-hmac", Guid.NewGuid(), digest));
        await Assert.ThrowsAsync<PostgresException>(() => Reserve(tenant, id, "agent", "outbound-api-key", Guid.NewGuid(), digest));
        await Assert.ThrowsAsync<PostgresException>(() => Reserve(tenant, id, "revoked", "outbound-api-key", Guid.NewGuid(), digest));
        await using var c = new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using var audit = new NpgsqlCommand("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='connection.credential_reserved'", c);
        audit.Parameters.AddWithValue(tenant); audit.Parameters.AddWithValue(id);
        Assert.Equal(1L, await audit.ExecuteScalarAsync());
    }

    [Fact]
    public async Task CompetingReservationsHaveExactlyOneWinnerAndNoPlaintextColumn()
    {
        var id = await CreateDraft(); var bytes = new byte[32];
        var results = await Task.WhenAll(Reserve(tenant, id, "owner", "outbound-api-key", Guid.NewGuid(), bytes),
            Reserve(tenant, id, "admin", "outbound-api-key", Guid.NewGuid(), bytes));
        Assert.Single(results, x => x.Status == "reserved"); Assert.Single(results, x => x.Status == "busy");
        await using var c = new NpgsqlConnection(db.ApplicationConnectionString); await c.OpenAsync();
        await using var forbidden = new NpgsqlCommand("SELECT * FROM integration.direct_credential_operations", c);
        var error = await Assert.ThrowsAsync<PostgresException>(() => forbidden.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }


    private async Task<(string Status, Guid? Id)> Poll(Guid t, Guid connection, string subject, Guid operation)
    {
        await using var c = new NpgsqlConnection(db.ApplicationConnectionString); await c.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", c, tx))
        { set.Parameters.AddWithValue(t.ToString()); await set.ExecuteNonQueryAsync(); }
        await using var cmd = new NpgsqlCommand("SELECT status,operation_id FROM platform.poll_direct_credential($1,$2,$3,$4,$5)",c,tx);
        foreach(object arg in new object[]{t,connection,operation,Issuer,subject}) cmd.Parameters.Add(new NpgsqlParameter{Value=arg});
        await using var row = await cmd.ExecuteReaderAsync(); Assert.True(await row.ReadAsync());
        var result=(row.GetString(0),row.IsDBNull(1)?(Guid?)null:row.GetGuid(1));
        await row.DisposeAsync(); await tx.CommitAsync(); return result;
    }

    [Fact]
    public async Task PollConcealsForeignTenantAndOtherActor()
    {
        var id=await CreateDraft(); var result=await Reserve(tenant,id,"owner","inbound-hmac",Guid.NewGuid(),new byte[32]);
        Assert.NotNull(result.Operation);
        Assert.Equal(("reserved",result.Operation),await Poll(tenant,id,"owner",result.Operation.Value));
        Assert.Equal(("not_found",(Guid?)null),await Poll(tenant,id,"admin",result.Operation.Value));
        Assert.Equal(("not_found",(Guid?)null),await Poll(other,id,"other",result.Operation.Value));
    }

    [Fact]
    public async Task ListReturnsOnlySlotMetadataForAuthorizedTenantAdministrator()
    {
        var id = await CreateDraft();
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync(); await using var ownerTx=await owner.BeginTransactionAsync();
            await using (var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,ownerTx))
            { setting.Parameters.AddWithValue(tenant.ToString()); await setting.ExecuteNonQueryAsync(); }
            await using var seed=new NpgsqlCommand("INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,'key-1','active')",owner,ownerTx);
            seed.Parameters.AddWithValue(tenant);seed.Parameters.AddWithValue(id);seed.Parameters.AddWithValue(Guid.NewGuid());
            await seed.ExecuteNonQueryAsync();await ownerTx.CommitAsync();
        }
        await using var c = new NpgsqlConnection(db.ApplicationConnectionString); await c.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", c, tx))
        { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
        await using var cmd = new NpgsqlCommand("SELECT slot,version,status,public_key_id FROM platform.list_direct_credentials($1,$2,$3,$4)",c,tx);
        foreach(object arg in new object[]{tenant,id,Issuer,"owner"}) cmd.Parameters.Add(new NpgsqlParameter{Value=arg});
        await using var reader=await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("inbound-hmac",reader.GetString(0)); Assert.Equal(1,reader.GetInt64(1));
        Assert.Equal("active",reader.GetString(2)); Assert.Equal("key-1",reader.GetString(3));
        Assert.False(await reader.ReadAsync());
        await reader.DisposeAsync(); await tx.CommitAsync();
    }

    [Fact]
    public async Task StaleRevisionAndMissingConnectionDoNotCreateOperations()
    {
        var id=await CreateDraft();
        Assert.Equal(("stale",(Guid?)null),await Reserve(tenant,id,"owner","inbound-hmac",Guid.NewGuid(),new byte[32],2));
        Assert.Equal(("not_found",(Guid?)null),await Reserve(tenant,Guid.NewGuid(),"owner","inbound-hmac",Guid.NewGuid(),new byte[32]));
        Assert.Equal(0,await Count("integration.direct_credential_operations",tenant));
    }

    [Fact]
    public async Task ReservationRetainsItsExpectedVersionAfterConnectionChanges()
    {
        var id=await CreateDraft();
        var result=await Reserve(tenant,id,"owner","inbound-hmac",Guid.NewGuid(),new byte[32],1);
        Assert.NotNull(result.Operation);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using var tx=await c.BeginTransactionAsync();
        await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx))
        { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
        await using(var update=new NpgsqlCommand("UPDATE integration.direct_connections SET version=2 WHERE tenant_id=$1 AND id=$2",c,tx))
        { update.Parameters.AddWithValue(tenant); update.Parameters.AddWithValue(id); await update.ExecuteNonQueryAsync(); }
        await using var read=new NpgsqlCommand("SELECT expected_version FROM integration.direct_credential_operations WHERE tenant_id=$1 AND id=$2",c,tx);
        read.Parameters.AddWithValue(tenant);read.Parameters.AddWithValue(result.Operation.Value);
        Assert.Equal(1L,await read.ExecuteScalarAsync());
        await tx.CommitAsync();
    }

    [Fact]
    public async Task AuditFailureRollsBackReservation()
    {
        var id = await CreateDraft();
        await using var c = new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using var block = new NpgsqlCommand("ALTER TABLE audit.entries ADD CONSTRAINT block_direct_reserve CHECK(action <> 'connection.credential_reserved')", c);
        await block.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<PostgresException>(() => Reserve(tenant,id,"owner","inbound-hmac",Guid.NewGuid(),new byte[32]));
        Assert.Equal(0, await Count("integration.direct_credential_operations", tenant));
    }
}
