using Npgsql;
using Xunit;

namespace Integration;

public sealed class DirectInboxAdmissionStorageTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task Admission_returns_duplicate_after_catalog_deactivation_without_duplicating_work()
    {
        var connection = Guid.NewGuid(); var reference = Guid.NewGuid(); var workflow = Guid.NewGuid();
        var inbox = Guid.NewGuid(); var digest = Enumerable.Repeat((byte)1,32).ToArray(); var hash = Enumerable.Repeat((byte)2,32).ToArray();
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        await using (var tx = await owner.BeginTransactionAsync())
        {
            await Tenant(owner,tx);
            foreach (var sql in new[] {
                "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'test','https://example.test','active')",
                "INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,gen_random_uuid(),'test','test','inbound-hmac',decode(repeat('00',32),'hex'),1,'published')",
                "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,'synthetic','active')",
                "INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema) VALUES($1,$2,1,'urn:test','test','/email','{}'::jsonb)",
                "INSERT INTO integration.direct_event_subscriptions(tenant_id,connection_id,schema_version,workflow_id,workflow_version) VALUES($1,$2,1,$4,1)" })
            {
                await using var c = new NpgsqlCommand(sql,owner,tx); c.Parameters.AddWithValue(tenant); c.Parameters.AddWithValue(connection);
                if (sql.Contains("$3")) c.Parameters.AddWithValue(reference); if (sql.Contains("$4")) { c.Parameters.AddWithValue(reference); c.Parameters.AddWithValue(workflow); }
                await c.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
        }
        await using (var tx = await owner.BeginTransactionAsync())
        {
            await Tenant(owner,tx);
            Assert.Equal("new",await Probe(owner,tx,connection,reference,digest,hash,1));
            await using var missing = new NpgsqlCommand("SELECT status FROM integration.admit_direct_inbox($1,$2,$3,$4,$5,$6,$7,$8,NULL)",owner,tx);
            foreach (var item in new object[] {tenant,connection,reference,1L,Guid.NewGuid(),new byte[32],hash,1}) missing.Parameters.AddWithValue(item);
            Assert.Equal("unavailable",await missing.ExecuteScalarAsync());
            await using var raw = new NpgsqlCommand("SELECT status FROM integration.admit_direct_inbox($1,$2,$3,$4,$5,$6,$7,$8,'plaintext-synthetic')",owner,tx);
            foreach (var item in new object[] {tenant,connection,reference,1L,Guid.NewGuid(),new byte[32],hash,1}) raw.Parameters.AddWithValue(item);
            Assert.Equal("unavailable",await raw.ExecuteScalarAsync());
            await tx.CommitAsync();
        }
        await using (var tx = await owner.BeginTransactionAsync())
        {
            await Tenant(owner,tx); var first = await Admit(owner,tx,connection,reference,inbox,digest,hash,1);
            Assert.Equal((inbox,"accepted"),first); await tx.CommitAsync();
        }
        await using (var tx = await owner.BeginTransactionAsync())
        {
            await Tenant(owner,tx);
            await using var deactivate = new NpgsqlCommand("UPDATE integration.direct_event_catalog SET active=false WHERE tenant_id=$1 AND connection_id=$2 AND schema_version=1",owner,tx);
            deactivate.Parameters.AddWithValue(tenant); deactivate.Parameters.AddWithValue(connection); await deactivate.ExecuteNonQueryAsync(); await tx.CommitAsync();
        }
        await using (var tx = await owner.BeginTransactionAsync())
        {
            await Tenant(owner,tx);
            Assert.Equal("duplicate",await Probe(owner,tx,connection,reference,digest,hash,1));
            Assert.Equal("conflict",await Probe(owner,tx,connection,reference,digest,new byte[32],1));
            var duplicate = await Admit(owner,tx,connection,reference,Guid.NewGuid(),digest,hash,1);
            Assert.Equal((inbox,"duplicate"),duplicate);
            var changed = await Admit(owner,tx,connection,reference,Guid.NewGuid(),digest,new byte[32],1);
            Assert.Equal((inbox,"conflict"),changed);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2",owner,tx);
            count.Parameters.AddWithValue(tenant); count.Parameters.AddWithValue(inbox); Assert.Equal(1L,await count.ExecuteScalarAsync());
        }
        // Terminal payload retention can remove ciphertext, but duplicate receipts and
        // conflict detection must continue to use the retained identity/hash/version.
        await using (var tx = await owner.BeginTransactionAsync())
        {
            await Tenant(owner,tx);
            await using (var finish = new NpgsqlCommand("UPDATE integration.direct_event_work SET state='completed' WHERE tenant_id=$1 AND inbox_id=$2",owner,tx))
            { finish.Parameters.AddWithValue(tenant);finish.Parameters.AddWithValue(inbox);await finish.ExecuteNonQueryAsync(); }
            await using (var terminal = new NpgsqlCommand("UPDATE integration.direct_event_inbox SET delivery_status='completed',terminal_at=clock_timestamp()-interval '31 days' WHERE tenant_id=$1 AND id=$2",owner,tx))
            { terminal.Parameters.AddWithValue(tenant);terminal.Parameters.AddWithValue(inbox);await terminal.ExecuteNonQueryAsync(); }
            await using (var purge = new NpgsqlCommand("SELECT integration.purge_direct_event_payloads($1,10)",owner,tx))
            { purge.Parameters.AddWithValue(tenant);Assert.Equal(1,await purge.ExecuteScalarAsync()); }
            await tx.CommitAsync();
        }
        await using (var tx = await owner.BeginTransactionAsync())
        {
            await Tenant(owner,tx);
            Assert.Equal("duplicate",await Probe(owner,tx,connection,reference,digest,hash,1));
            Assert.Equal((inbox,"duplicate"),await Admit(owner,tx,connection,reference,Guid.NewGuid(),digest,hash,1));
            Assert.Equal((inbox,"conflict"),await Admit(owner,tx,connection,reference,Guid.NewGuid(),digest,new byte[32],1));
            await using var check = new NpgsqlCommand("SELECT ciphertext IS NULL, count(*) OVER() FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2",owner,tx);
            check.Parameters.AddWithValue(tenant);check.Parameters.AddWithValue(inbox);
            await using var reader=await check.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.True(reader.GetBoolean(0));Assert.Equal(1L,reader.GetInt64(1));
        }
        await using (var tx = await owner.BeginTransactionAsync())
        {
            await Tenant(owner,tx);
            await using var activate = new NpgsqlCommand("UPDATE integration.direct_event_catalog SET active=true WHERE tenant_id=$1 AND connection_id=$2 AND schema_version=1",owner,tx);
            activate.Parameters.AddWithValue(tenant); activate.Parameters.AddWithValue(connection); await activate.ExecuteNonQueryAsync(); await tx.CommitAsync();
        }
        var concurrentDigest = Enumerable.Repeat((byte)3,32).ToArray();
        using var limit = new SemaphoreSlim(12);
        async Task<(Guid,string)> SendConcurrent(byte[] idHash, byte[] bodyHash)
        {
            await limit.WaitAsync();
            try
            {
                await using var client = new NpgsqlConnection(db.MigrationConnectionString); await client.OpenAsync();
                await using var tx = await client.BeginTransactionAsync(); await Tenant(client,tx);
                var result = await Admit(client,tx,connection,reference,Guid.NewGuid(),idHash,bodyHash,1);
                await tx.CommitAsync(); return result;
            }
            finally { limit.Release(); }
        }
        var receipts = await Task.WhenAll(Enumerable.Range(0,100).Select(_ => SendConcurrent(concurrentDigest,hash)));
        Assert.Single(receipts, item => item.Item2 == "accepted"); Assert.Equal(99,receipts.Count(item => item.Item2 == "duplicate"));
        Assert.Single(receipts.Select(item => item.Item1).Distinct());
        await using (var tx = await owner.BeginTransactionAsync())
        {
            await Tenant(owner,tx);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2",owner,tx);
            count.Parameters.AddWithValue(tenant); count.Parameters.AddWithValue(receipts[0].Item1); Assert.Equal(1L,await count.ExecuteScalarAsync());
        }
        var conflictDigest = Enumerable.Repeat((byte)4,32).ToArray();
        var conflict = await Task.WhenAll(SendConcurrent(conflictDigest,hash), SendConcurrent(conflictDigest,new byte[32]));
        Assert.Single(conflict, item => item.Item2 == "accepted"); Assert.Single(conflict, item => item.Item2 == "conflict");
        Assert.Equal(conflict[0].Item1, conflict[1].Item1);
    }
    [Theory]
    [InlineData(false, false, "duplicate")]
    [InlineData(true, false, "conflict")]
    [InlineData(false, true, "conflict")]
    public async Task Waiting_admission_observes_committed_identity_before_inactive_catalog(bool differentBody, bool differentVersion, string expected)
    {
        var connection=Guid.NewGuid();var reference=Guid.NewGuid();var workflow=Guid.NewGuid();var inbox=Guid.NewGuid();
        var identity=Enumerable.Repeat((byte)11,32).ToArray();var body=Enumerable.Repeat((byte)12,32).ToArray();
        await using var first=new NpgsqlConnection(db.MigrationConnectionString);await first.OpenAsync();
        await using(var setup=await first.BeginTransactionAsync())
        {
            await Tenant(first,setup);
            foreach(var sql in new[]{
                "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'test','https://example.test','active')",
                "INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,gen_random_uuid(),'test','test','inbound-hmac',decode(repeat('00',32),'hex'),1,'published')",
                "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,'synthetic','active')",
                "INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema) VALUES($1,$2,1,'urn:test','test','/email','{}'::jsonb)",
                "INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema) VALUES($1,$2,2,'urn:test','test','/email','{}'::jsonb)",
                "INSERT INTO integration.direct_event_subscriptions(tenant_id,connection_id,schema_version,workflow_id,workflow_version) VALUES($1,$2,1,$4,1)"})
            {
                await using var cmd=new NpgsqlCommand(sql,first,setup);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);
                if(sql.Contains("$3"))cmd.Parameters.AddWithValue(reference);
                if(sql.Contains("$4")){cmd.Parameters.AddWithValue(reference);cmd.Parameters.AddWithValue(workflow);}
                await cmd.ExecuteNonQueryAsync();
            }
            await setup.CommitAsync();
        }
        await using var waiting=new NpgsqlConnection(db.MigrationConnectionString);await waiting.OpenAsync();
        await using(var probe=await waiting.BeginTransactionAsync())
        {
            await Tenant(waiting,probe);
            Assert.Equal("new",await Probe(waiting,probe,connection,reference,identity,differentBody?new byte[32]:body,differentVersion?2:1));
            await probe.CommitAsync();
        }
        await using var winner=await first.BeginTransactionAsync();await Tenant(first,winner);
        Assert.Equal((inbox,"accepted"),await Admit(first,winner,connection,reference,inbox,identity,body,1));
        await using(var deactivate=new NpgsqlCommand("UPDATE integration.direct_event_catalog SET active=false WHERE (tenant_id,connection_id)=($1,$2)",first,winner))
        {deactivate.Parameters.AddWithValue(tenant);deactivate.Parameters.AddWithValue(connection);await deactivate.ExecuteNonQueryAsync();}
        await using var retry=await waiting.BeginTransactionAsync();await Tenant(waiting,retry);
        var pending=Admit(waiting,retry,connection,reference,Guid.NewGuid(),identity,differentBody?new byte[32]:body,differentVersion?2:1);
        await using var observer=new NpgsqlConnection(db.MigrationConnectionString);await observer.OpenAsync();
        var deadline=DateTime.UtcNow.AddSeconds(10);var blocked=false;
        while(DateTime.UtcNow<deadline)
        {
            await using var cmd=new NpgsqlCommand("SELECT wait_event_type='Lock' FROM pg_stat_activity WHERE pid=$1",observer);cmd.Parameters.AddWithValue(waiting.ProcessID);
            blocked=(await cmd.ExecuteScalarAsync()) is true;if(blocked)break;Assert.False(pending.IsCompleted);await Task.Delay(20);
        }
        Assert.True(blocked,"Retry did not wait on the admission fence.");await winner.CommitAsync();
        Assert.Equal((inbox,expected),await pending.WaitAsync(TimeSpan.FromSeconds(10)));await retry.CommitAsync();
        await using var verify=await observer.BeginTransactionAsync();await Tenant(observer,verify);
        await using var count=new NpgsqlCommand("SELECT count(*) FROM integration.direct_event_work WHERE (tenant_id,inbox_id)=($1,$2)",observer,verify);
        count.Parameters.AddWithValue(tenant);count.Parameters.AddWithValue(inbox);Assert.Equal(1L,await count.ExecuteScalarAsync());
    }
    private async Task<string> Probe(NpgsqlConnection c,NpgsqlTransaction tx,Guid connection,Guid reference,byte[] digest,byte[] hash,int schema)
    {
        await using var cmd=new NpgsqlCommand("SELECT status FROM integration.probe_direct_inbox($1,$2,$3,$4,$5,$6,$7)",c,tx);
        foreach(var item in new object[]{tenant,connection,reference,1L,digest,hash,schema})cmd.Parameters.AddWithValue(item);
        return Assert.IsType<string>(await cmd.ExecuteScalarAsync());
    }
    private async Task<(Guid,string)> Admit(NpgsqlConnection c,NpgsqlTransaction tx,Guid connection,Guid reference,Guid inbox,byte[] digest,byte[] hash,int schema)
    {
        await using var cmd = new NpgsqlCommand("SELECT inbox_id,status FROM integration.admit_direct_inbox($1,$2,$3,$4,$5,$6,$7,$8,$9)",c,tx);
        foreach(var item in new object[] {tenant,connection,reference,1L,inbox,digest,hash,schema,"vault:v1:synthetic"}) cmd.Parameters.AddWithValue(item);
        await using var reader=await cmd.ExecuteReaderAsync(); Assert.True(await reader.ReadAsync()); return(reader.GetGuid(0),reader.GetString(1));
    }
    private async Task Tenant(NpgsqlConnection c,NpgsqlTransaction tx)
    { await using var cmd=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx);cmd.Parameters.AddWithValue(tenant.ToString());await cmd.ExecuteNonQueryAsync(); }
}
