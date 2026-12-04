using Npgsql;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;
using Integration.Fixtures;
using Xunit;

namespace Integration;

public sealed class DirectActionOutboxStorageTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task MigrationUpgradeWithExistingRowsAndRestrictedRoles()
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT relrowsecurity, relforcerowsecurity FROM pg_class WHERE oid='integration.direct_action_outbox'::regclass",owner);
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync()); Assert.True(reader.GetBoolean(0)); Assert.True(reader.GetBoolean(1));
        await reader.DisposeAsync();
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        await using var forbidden = new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox",app);
        var error = await Assert.ThrowsAsync<PostgresException>(() => forbidden.ExecuteScalarAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);
    }
    [Theory]
    [InlineData("direct_action_reconciliation", false)]
    [InlineData("direct_action_reconciliation", true)]
    [InlineData("direct_action_outbox", false)]
    [InlineData("direct_action_outbox", true)]
    [InlineData("direct_action_attempt", false)]
    [InlineData("direct_action_attempt", true)]
    [InlineData("direct_action_worker_authority", false)]
    [InlineData("direct_action_worker_authority", true)]
    [InlineData("direct_action_grants", false)]
    [InlineData("direct_action_grants", true)]
    [InlineData("direct_action_grant_audit", false)]
    [InlineData("direct_action_grant_audit", true)]
    public async Task RoleValidationRejectsMissingForcedRlsOrDirectPrivilege(string table, bool grant)
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        var role = new NpgsqlCommandBuilder().QuoteIdentifier(db.ApplicationRole);
        var sql = grant ? $"GRANT SELECT ON integration.{table} TO {role}" : $"ALTER TABLE integration.{table} NO FORCE ROW LEVEL SECURITY";
        await using var change = new NpgsqlCommand(sql,owner); await change.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }
    [Fact]
    public async Task ApplicationRoleCannotGainEnqueueFunction()
    {
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();
        var role=new NpgsqlCommandBuilder().QuoteIdentifier(db.ApplicationRole);
        await using var grant=new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION platform.enqueue_direct_action(uuid,uuid,bigint,integer,uuid,uuid,bytea,text,uuid,bigint) TO {role}",owner);
        await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }

    [Theory]
    [InlineData("platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid)")]
    [InlineData("platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid)")]
    [InlineData("platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid)")]
    [InlineData("platform.recover_direct_action(uuid,uuid)")]
    [InlineData("platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid)")]
    [InlineData("platform.read_direct_action_contract(uuid,uuid,uuid)")]
    [InlineData("platform.read_direct_action_attempt_context(uuid,uuid,uuid)")]
    [InlineData("platform.claim_direct_action(uuid,text,integer)")]
    [InlineData("platform.read_direct_action_lease(uuid,uuid,uuid)")]
    [InlineData("platform.permit_direct_action(uuid,uuid,uuid)")]
    [InlineData("platform.permit_direct_action_permanent_v1(uuid,uuid,uuid)")]
    [InlineData("platform.set_direct_action_grant(uuid,uuid,integer,boolean,uuid)")]
    [InlineData("platform.unchecked_permit_direct_action(uuid,uuid,uuid)")]
    public async Task ApplicationRoleCannotGainActionAuthorityFunctions(string signature)
    {
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();
        await DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true);
        await using var grant=new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION {signature} TO {new NpgsqlCommandBuilder().QuoteIdentifier(db.ApplicationRole)}",owner);await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }

    [Fact]
    public async Task AuthorityRollbackRefusesRemainingFunctionGrant()
    {
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();
        await using(var grant=new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION platform.claim_direct_action(uuid,text,integer) TO {new NpgsqlCommandBuilder().QuoteIdentifier(db.ApplicationRole)}",owner)) await grant.ExecuteNonQueryAsync();
        await using var context=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        var error=await Assert.ThrowsAsync<PostgresException>(()=>context.GetService<IMigrator>().MigrateAsync("20261201087200_DirectActionLeaseRead"));
        Assert.Equal("DIRECT_ACTION_WORKER_RECOVERY_ROLLBACK_UNSAFE",error.MessageText);
    }

    [Fact]
    public async Task AdmissionRollbackRefusesRemainingFunctionGrant()
    {
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();
        await using(var grant=new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION platform.claim_direct_action(uuid,text,integer) TO {new NpgsqlCommandBuilder().QuoteIdentifier(db.ApplicationRole)}",owner)) await grant.ExecuteNonQueryAsync();
        await using var context=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        var error=await Assert.ThrowsAsync<PostgresException>(()=>context.GetService<IMigrator>().MigrateAsync("20261201087300_DirectActionAuthority"));
        Assert.Equal("DIRECT_ACTION_WORKER_RECOVERY_ROLLBACK_UNSAFE",error.MessageText);
    }

    [Fact]
    public async Task DuplicateIntentReturnsSameIdAndChangedPayloadConflicts()
    {
        var connection = Guid.NewGuid(); await Seed(connection);
        var operation = Guid.NewGuid(); var firstId = Guid.NewGuid();
        await using var c = new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using var tx = await c.BeginTransactionAsync(); await SetTenant(c,tx,tenant);
        var first = await Enqueue(c,tx,tenant,connection,operation,firstId,new byte[32]);
        Assert.Equal(("created",firstId),first);
        var duplicate = await Enqueue(c,tx,tenant,connection,operation,Guid.NewGuid(),new byte[32]);
        Assert.Equal(("duplicate",firstId),duplicate);
        var changed = await Enqueue(c,tx,tenant,connection,operation,Guid.NewGuid(),Enumerable.Repeat((byte)1,32).ToArray());
        Assert.Equal("conflict",changed.status);
        await tx.CommitAsync();
        Assert.Equal(1,await Count("integration.direct_action_outbox",tenant));
    }

    [Fact]
    public async Task BusinessAndActionCommitOrRollbackTogether()
    {
        var connection=Guid.NewGuid(); await Seed(connection);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        var business=Guid.NewGuid();
        await using(var tx=await c.BeginTransactionAsync())
        {
            await SetTenant(c,tx,tenant);
            await using(var insert=new NpgsqlCommand("INSERT INTO crm.contacts(tenant_id,id,display_name) VALUES($1,$2,'synthetic')",c,tx)) {insert.Parameters.AddWithValue(tenant);insert.Parameters.AddWithValue(business);await insert.ExecuteNonQueryAsync();}
            Assert.Equal("created",(await Enqueue(c,tx,tenant,connection,Guid.NewGuid(),Guid.NewGuid(),new byte[32])).status);
            await tx.RollbackAsync();
        }
        Assert.Equal(0,await Count("crm.contacts",tenant));
        Assert.Equal(0,await Count("integration.direct_action_outbox",tenant));
    }

    [Fact]
    public async Task MissingOrStaleContactVersionNeverEnqueues()
    {
        var connection=Guid.NewGuid(); var contact=Guid.NewGuid(); await Seed(connection);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await SetTenant(c,tx,tenant);
        Assert.Equal("contact_stale",(await EnqueueContact(c,tx,connection,contact,1)).status);
        await using(var insert=new NpgsqlCommand("INSERT INTO crm.contacts(tenant_id,id,display_name,version) VALUES($1,$2,'synthetic',2)",c,tx)) {insert.Parameters.AddWithValue(tenant);insert.Parameters.AddWithValue(contact);await insert.ExecuteNonQueryAsync();}
        Assert.Equal("contact_stale",(await EnqueueContact(c,tx,connection,contact,1)).status);
        Assert.Equal("created",(await EnqueueContact(c,tx,connection,contact,2)).status);
        await tx.CommitAsync(); Assert.Equal(1,await Count("integration.direct_action_outbox",tenant));
    }
    private async Task<(string status,Guid? id)> EnqueueContact(NpgsqlConnection c,NpgsqlTransaction tx,Guid connection,Guid contact,long version)
    {
        await using var cmd=new NpgsqlCommand("SELECT status,action_id FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj',$6,$7)",c,tx);
        foreach(var v in new object[]{tenant,connection,Guid.NewGuid(),Guid.NewGuid(),new byte[32],contact,version})cmd.Parameters.AddWithValue(v);
        await using var reader=await cmd.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());return(reader.GetString(0),reader.IsDBNull(1)?null:reader.GetGuid(1));
    }

    [Fact]
    public async Task OtherTenantCannotReadOrEnqueue()
    {
        var connection=Guid.NewGuid();await Seed(connection);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        await using(var seedTx=await c.BeginTransactionAsync()) {await SetTenant(c,seedTx,tenant);Assert.Equal("created",(await Enqueue(c,seedTx,tenant,connection,Guid.NewGuid(),Guid.NewGuid(),new byte[32])).status);await seedTx.CommitAsync();}
        await using var tx=await c.BeginTransactionAsync();await SetTenant(c,tx,other);
        await using(var read=new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox",c,tx)) Assert.Equal(0L,await read.ExecuteScalarAsync());
        var denied=await Assert.ThrowsAsync<PostgresException>(()=>Enqueue(c,tx,tenant,connection,Guid.NewGuid(),Guid.NewGuid(),new byte[32]));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
    }
    [Fact]
    public async Task DisabledOrChangedConnectionCannotEnqueue()
    {
        var connection=Guid.NewGuid();await Seed(connection);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        await using(var tx=await c.BeginTransactionAsync())
        {
            await SetTenant(c,tx,tenant);
            await using var update=new NpgsqlCommand("UPDATE integration.direct_connections SET state='disabled',version=version+1 WHERE (tenant_id,id)=($1,$2)",c,tx);
            update.Parameters.AddWithValue(tenant);update.Parameters.AddWithValue(connection);await update.ExecuteNonQueryAsync();await tx.CommitAsync();
        }
        await using(var tx=await c.BeginTransactionAsync())
        { await SetTenant(c,tx,tenant);Assert.Equal("inactive",(await Enqueue(c,tx,tenant,connection,Guid.NewGuid(),Guid.NewGuid(),new byte[32])).status);await tx.CommitAsync(); }
        Assert.Equal(0,await Count("integration.direct_action_outbox",tenant));
    }
    [Fact]
    public async Task ConcurrentSameOperationHasOneIntent()
    {
        var connection=Guid.NewGuid();var operation=Guid.NewGuid();await Seed(connection);
        using var gate=new SemaphoreSlim(20);
        async Task<(string status,Guid? id)> Invoke()
        {
            await gate.WaitAsync();
            try {await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await SetTenant(c,tx,tenant);
            var result=await Enqueue(c,tx,tenant,connection,operation,Guid.NewGuid(),new byte[32]);await tx.CommitAsync();return result;}
            finally {gate.Release();}
        }
        var results=await Task.WhenAll(Enumerable.Range(0,100).Select(_=>Invoke()));
        Assert.Single(results.Where(x=>x.status=="created"));Assert.Equal(99,results.Count(x=>x.status=="duplicate"));Assert.Single(results.Select(x=>x.id).Distinct());
        Assert.Equal(1,await Count("integration.direct_action_outbox",tenant));
    }

    [Fact]
    public async Task ActiveWorkBlocksRollback()
    {
        var connection=Guid.NewGuid();await Seed(connection);
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();
        await using(var tx=await owner.BeginTransactionAsync()) {await SetTenant(owner,tx,tenant);Assert.Equal("created",(await Enqueue(owner,tx,tenant,connection,Guid.NewGuid(),Guid.NewGuid(),new byte[32])).status);await tx.CommitAsync();}
        await using var ctx=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        var error=await Assert.ThrowsAsync<PostgresException>(()=>ctx.GetService<IMigrator>().MigrateAsync("20261201086600_DirectActionOutbox"));
        Assert.Equal("DIRECT_ACTION_WORKER_RECOVERY_ROLLBACK_UNSAFE",error.MessageText);Assert.Equal(1,await Count("integration.direct_action_outbox",tenant));
    }

    [Fact]
    public async Task PreparedIntentCommitsEncryptedWithBusinessMutation()
    {
        var connection=Guid.NewGuid();await Seed(connection);
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);
            var outbox=new DirectActionOutbox(transit);var body="synthetic-private-contact@example.test"u8.ToArray();
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,body,default);
            Assert.True(prepared.Success);var intent=Assert.IsType<DirectActionIntent>(prepared.Intent);
            await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
            await using(var tx=await c.BeginTransactionAsync())
            {
                await SetTenant(c,tx,tenant);
                await using(var business=new NpgsqlCommand("INSERT INTO crm.contacts(tenant_id,id,display_name) VALUES($1,$2,'synthetic')",c,tx)) { business.Parameters.AddWithValue(tenant); business.Parameters.AddWithValue(Guid.NewGuid()); await business.ExecuteNonQueryAsync(); }
                var result=await outbox.EnqueueAsync(c,tx,intent,default);
                Assert.Equal("created",result.Status);Assert.Equal(intent.ActionId,result.ActionId);await tx.CommitAsync();
            }
            Assert.Equal(1,await Count("crm.contacts",tenant));
            await using(var tx=await c.BeginTransactionAsync())
            {
                await SetTenant(c,tx,tenant);await using var query=new NpgsqlCommand("SELECT ciphertext FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2",c,tx);
                query.Parameters.AddWithValue(tenant);query.Parameters.AddWithValue(intent.ActionId);var cipher=Assert.IsType<string>(await query.ExecuteScalarAsync());
                Assert.DoesNotContain("synthetic-private",cipher);var plaintext=await transit.DecryptAsync(tenant,connection,intent.ActionId,1,cipher,default);
                Assert.True(plaintext.Success);Assert.Equal(body,plaintext.Plaintext);
            }
        }
        finally {await fixture.DisposeAsync();}
    }

    [Fact]
    public async Task ActiveWorkBlocksPurgeAndTerminalTombstoneSurvives()
    {
        var connection=Guid.NewGuid();var op=Guid.NewGuid();var action=Guid.NewGuid();await Seed(connection);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await SetTenant(c,tx,tenant);
        Assert.Equal("created",(await Enqueue(c,tx,tenant,connection,op,action,new byte[32])).status);
        async Task<string> Purge() {await using var cmd=new NpgsqlCommand("SELECT platform.purge_direct_action_payload($1,$2)",c,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(action);return Assert.IsType<string>(await cmd.ExecuteScalarAsync());}
        Assert.Equal("blocked",await Purge());
        await using(var mark=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET state='succeeded',purge_after=clock_timestamp()-interval '1 day',retention_hold=true WHERE (tenant_id,id)=($1,$2)",c,tx)) {mark.Parameters.AddWithValue(tenant);mark.Parameters.AddWithValue(action);await mark.ExecuteNonQueryAsync();}
        Assert.Equal("blocked",await Purge());
        await using(var replay=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET retention_hold=false,replay_pending=true WHERE (tenant_id,id)=($1,$2)",c,tx)) {replay.Parameters.AddWithValue(tenant);replay.Parameters.AddWithValue(action);await replay.ExecuteNonQueryAsync();}
        Assert.Equal("blocked",await Purge());
        await using(var release=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET retention_hold=false,replay_pending=false WHERE (tenant_id,id)=($1,$2)",c,tx)) {release.Parameters.AddWithValue(tenant);release.Parameters.AddWithValue(action);await release.ExecuteNonQueryAsync();}
        Assert.Equal("purged",await Purge());Assert.Equal("already_purged",await Purge());
        Assert.Equal(("duplicate",action),(await Enqueue(c,tx,tenant,connection,op,Guid.NewGuid(),new byte[32])));
        await tx.CommitAsync();Assert.Equal(1,await Count("integration.direct_action_outbox",tenant));
    }

    [Fact]
    public async Task RestrictedSyntheticProducerCommitsBusinessAndEncryptedIntent()
    {
        var connection=Guid.NewGuid();await Seed(connection);var login="action_fixture_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}"); }
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();
            await PostgresFixture.ExecuteAsync(owner,$"""
                CREATE FUNCTION platform.synthetic_action_business(p uuid) RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
                BEGIN
                  IF nullif(current_setting('crm.tenant_id',true),'')::uuid IS DISTINCT FROM '{tenant:D}'::uuid THEN RAISE insufficient_privilege; END IF;
                  INSERT INTO crm.contacts(tenant_id,id,display_name) VALUES('{tenant:D}'::uuid,p,'synthetic');
                END $f$;
                REVOKE ALL ON FUNCTION platform.synthetic_action_business(uuid) FROM PUBLIC;
                GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(login)};
                GRANT EXECUTE ON FUNCTION platform.synthetic_action_business(uuid),platform.enqueue_direct_action(uuid,uuid,bigint,integer,uuid,uuid,bytea,text,uuid,bigint) TO {PostgresFixture.Quote(login)};
                """);
        }
        var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var outbox=new DirectActionOutbox(new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity));
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"synthetic-private"u8.ToArray(),default);Assert.True(prepared.Success);
            var cs=new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString;
            await using var producer=new NpgsqlConnection(cs);await producer.OpenAsync();
            await using(var denied=new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox",producer)) {var ex=await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,ex.SqlState);}
            await using(var tx=await producer.BeginTransactionAsync())
            {
                await SetTenant(producer,tx,tenant);
                await using(var business=new NpgsqlCommand("SELECT platform.synthetic_action_business($1)",producer,tx)) {business.Parameters.AddWithValue(Guid.NewGuid());await business.ExecuteNonQueryAsync();}
                var result=await outbox.EnqueueAsync(producer,tx,prepared.Intent!,default);Assert.Equal("created",result.Status);await tx.CommitAsync();
            }
            Assert.Equal(1,await Count("crm.contacts",tenant));Assert.Equal(1,await Count("integration.direct_action_outbox",tenant));
        }
        finally {await fixture.DisposeAsync();}
    }

    [Fact]
    public async Task TransitOutageNoBusinessCommit()
    {
        var connection=Guid.NewGuid();await Seed(connection);var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            await fixture.SealForTestAsync();
            var outbox=new DirectActionOutbox(new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity));
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"synthetic"u8.ToArray(),default);
            Assert.False(prepared.Success);Assert.Null(prepared.Intent);Assert.NotEqual(Guid.Empty,prepared.CorrelationId);
            Assert.Equal(0,await Count("crm.contacts",tenant));Assert.Equal(0,await Count("integration.direct_action_outbox",tenant));
        }
        finally {await fixture.DisposeAsync();}
    }

    [Fact]
    public async Task EnqueuePinsVersionedCapabilityAndRejectsMutation()
    {
        var connection=Guid.NewGuid();await Seed(connection,idempotent:true);var action=Guid.NewGuid();
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await SetTenant(c,tx,tenant);
        Assert.Equal("created",(await Enqueue(c,tx,tenant,connection,Guid.NewGuid(),action,new byte[32])).status);
        await using(var query=new NpgsqlCommand("SELECT delivery_guarantee,completion_guarantee,dedup_retention_seconds FROM integration.direct_action_outbox WHERE (tenant_id,id)=($1,$2)",c,tx))
        {query.Parameters.AddWithValue(tenant);query.Parameters.AddWithValue(action);await using var r=await query.ExecuteReaderAsync();Assert.True(await r.ReadAsync());Assert.Equal("receiver_idempotent",r.GetString(0));Assert.Equal("synchronous_effect",r.GetString(1));Assert.Equal(86400,r.GetInt32(2));}
        await using(var mutate=new NpgsqlCommand("UPDATE integration.direct_action_catalog SET delivery_guarantee='unverified',dedup_retention_seconds=NULL WHERE (tenant_id,connection_id)=($1,$2)",c,tx))
        {mutate.Parameters.AddWithValue(tenant);mutate.Parameters.AddWithValue(connection);var ex=await Assert.ThrowsAsync<PostgresException>(()=>mutate.ExecuteNonQueryAsync());Assert.Equal("DIRECT_ACTION_CATALOG_IMMUTABLE",ex.MessageText);}
    }

    [Fact]
    public async Task UnavailableKeyLeavesEncryptedWorkIntact()
    {
        var connection=Guid.NewGuid();await Seed(connection);var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        try
        {
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"synthetic-private"u8.ToArray(),default);Assert.True(prepared.Success);
            await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using(var tx=await c.BeginTransactionAsync())
            {await SetTenant(c,tx,tenant);Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);await tx.CommitAsync();}
            await fixture.SealForTestAsync();
            var result=await transit.DecryptAsync(tenant,connection,prepared.Intent!.ActionId,1,prepared.Intent.Ciphertext,default);
            Assert.False(result.Success);Assert.Null(result.Plaintext);Assert.NotEqual(Guid.Empty,result.CorrelationId);
            Assert.Equal(1,await Count("integration.direct_action_outbox",tenant));
        }
        finally {await fixture.DisposeAsync();}
    }

    [Fact]
    public async Task UpgradePreservesLegacyCatalogAsUnverified()
    {
        var legacyDb=new PostgresFixture(durableCommits:true);await legacyDb.InitializeAsync();
        try
        {
            var legacyTenant=Guid.NewGuid();var connection=Guid.NewGuid();
            await using var owner=new NpgsqlConnection(legacyDb.MigrationConnectionString);await owner.OpenAsync();
            await using var ctx=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
            var migrator=ctx.GetService<IMigrator>();await migrator.MigrateAsync("20261201086800_DirectActionRetention");
            await using(var tx=await owner.BeginTransactionAsync())
            {
                await using(var create=new NpgsqlCommand("INSERT INTO platform.tenants VALUES($1,'legacy','active',now())",owner,tx)){create.Parameters.AddWithValue(legacyTenant);await create.ExecuteNonQueryAsync();}
                await SetTenant(owner,tx,legacyTenant);
                foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'legacy','https://example.test','active')","INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/receive','/email','{}','{}')"})
                {await using var cmd=new NpgsqlCommand(sql,owner,tx);cmd.Parameters.AddWithValue(legacyTenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
                await tx.CommitAsync();
            }
            await migrator.MigrateAsync();
            await using var tx2=await owner.BeginTransactionAsync();await SetTenant(owner,tx2,legacyTenant);
            await using var query=new NpgsqlCommand("SELECT delivery_guarantee,completion_guarantee,dedup_retention_seconds FROM integration.direct_action_catalog WHERE (tenant_id,connection_id)=($1,$2)",owner,tx2);
            query.Parameters.AddWithValue(legacyTenant);query.Parameters.AddWithValue(connection);await using var r=await query.ExecuteReaderAsync();Assert.True(await r.ReadAsync());
            Assert.Equal("unverified",r.GetString(0));Assert.Equal("unverified",r.GetString(1));Assert.True(r.IsDBNull(2));
        }
        finally {await legacyDb.DisposeAsync();}
    }

    [Fact]
    public async Task CredentialRevocationCommittedBeforeEnqueueBlocksIntent()
    {
        var connection=Guid.NewGuid();await Seed(connection);
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();await using var revoke=await owner.BeginTransactionAsync();await SetTenant(owner,revoke,tenant);
        await using(var row=new NpgsqlCommand("SELECT version FROM integration.direct_connections WHERE (tenant_id,id)=($1,$2) FOR UPDATE",owner,revoke)) {row.Parameters.AddWithValue(tenant);row.Parameters.AddWithValue(connection);await row.ExecuteScalarAsync();}
        await using(var op=new NpgsqlCommand("INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) SELECT tenant_id,connection_id,reference_id,gen_random_uuid(),'fixture','fixture',slot,decode(repeat('00',32),'hex'),1,'published' FROM integration.direct_credential_bindings WHERE (tenant_id,connection_id,slot)=($1,$2,'outbound-api-key')",owner,revoke)) {op.Parameters.AddWithValue(tenant);op.Parameters.AddWithValue(connection);await op.ExecuteNonQueryAsync();}
        await using(var change=new NpgsqlCommand("UPDATE integration.direct_credential_bindings SET status='revoked' WHERE (tenant_id,connection_id,slot)=($1,$2,'outbound-api-key')",owner,revoke)) {change.Parameters.AddWithValue(tenant);change.Parameters.AddWithValue(connection);await change.ExecuteNonQueryAsync();}
        async Task<(string status,Guid? id)> Invoke()
        {await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await SetTenant(c,tx,tenant);var result=await Enqueue(c,tx,tenant,connection,Guid.NewGuid(),Guid.NewGuid(),new byte[32]);await tx.CommitAsync();return result;}
        var waiting=Invoke();await using var observer=new NpgsqlConnection(db.AdminConnectionString);await observer.OpenAsync();
        var deadline=DateTime.UtcNow.AddSeconds(20);bool blocked=false;
        while(DateTime.UtcNow<deadline)
        {
            await using var cmd=new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE wait_event_type='Lock' AND $1=ANY(pg_blocking_pids(pid)))",observer);cmd.Parameters.AddWithValue(owner.ProcessID);
            if((await cmd.ExecuteScalarAsync()) is true) {blocked=true;break;}
            Assert.False(waiting.IsCompleted);await Task.Delay(20);
        }
        Assert.True(blocked);await revoke.CommitAsync();Assert.Equal("inactive",(await waiting.WaitAsync(TimeSpan.FromSeconds(10))).status);
        Assert.Equal(0,await Count("integration.direct_action_outbox",tenant));
    }

    [Fact]
    public async Task DuplicateReceiptSurvivesDisableAfterWaitingForConnectionLock()
    {
        var connection=Guid.NewGuid();var operation=Guid.NewGuid();var action=Guid.NewGuid();await Seed(connection);
        await using var winner=new NpgsqlConnection(db.MigrationConnectionString);await winner.OpenAsync();await using var winnerTx=await winner.BeginTransactionAsync();await SetTenant(winner,winnerTx,tenant);
        Assert.Equal("created",(await Enqueue(winner,winnerTx,tenant,connection,operation,action,new byte[32])).status);
        await using var disabler=new NpgsqlConnection(db.MigrationConnectionString);await disabler.OpenAsync();await using var disableTx=await disabler.BeginTransactionAsync();await SetTenant(disabler,disableTx,tenant);
        await using var observer=new NpgsqlConnection(db.AdminConnectionString);await observer.OpenAsync();
        async Task WaitBlocked(int blocker,int minimum=1)
        {
            var until=DateTime.UtcNow.AddSeconds(20);
            while(DateTime.UtcNow<until) {await using var q=new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE wait_event_type='Lock' AND ($1=ANY(pg_blocking_pids(pid)) OR $2=ANY(pg_blocking_pids(pid)))",observer);q.Parameters.AddWithValue(blocker);q.Parameters.AddWithValue(disabler.ProcessID);if((long)(await q.ExecuteScalarAsync())!>=minimum)return;await Task.Delay(20);}
            throw new Xunit.Sdk.XunitException("Expected database lock waiter");
        }
        await using var disable=new NpgsqlCommand("UPDATE integration.direct_connections SET state='disabled',version=version+1 WHERE (tenant_id,id)=($1,$2)",disabler,disableTx);disable.Parameters.AddWithValue(tenant);disable.Parameters.AddWithValue(connection);
        var disabling=disable.ExecuteNonQueryAsync();await WaitBlocked(winner.ProcessID);
        async Task<(string status,Guid? id)> Retry(byte[] hash)
        {await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await SetTenant(c,tx,tenant);var result=await Enqueue(c,tx,tenant,connection,operation,Guid.NewGuid(),hash);await tx.CommitAsync();return result;}
        var duplicate=Retry(new byte[32]);var conflict=Retry(Enumerable.Repeat((byte)1,32).ToArray());await WaitBlocked(winner.ProcessID,3);
        await winnerTx.CommitAsync();await disabling;await disableTx.CommitAsync();
        Assert.Equal(("duplicate",action),await duplicate.WaitAsync(TimeSpan.FromSeconds(20)));Assert.Equal("conflict",(await conflict.WaitAsync(TimeSpan.FromSeconds(20))).status);
    }

    [Fact]
    public async Task EnqueueDatabaseErrorHasSafeReasonAndLeavesTransactionAborted()
    {
        await using var c=new NpgsqlConnection(db.ApplicationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();
        var intent=new DirectActionIntent(tenant,Guid.NewGuid(),1,1,Guid.NewGuid(),Guid.NewGuid(),null,null,new byte[32],"vault:v1:c2VjcmV0");
        var result=await new DirectActionOutbox(null!).EnqueueAsync(c,tx,intent,default);
        Assert.Equal("unavailable",result.Status);Assert.Equal("ACTION_STORAGE_UNAVAILABLE",result.Reason);Assert.NotEqual(Guid.Empty,result.CorrelationId);
        Assert.DoesNotContain("c2VjcmV0",result.ToString());
        await using var probe=new NpgsqlCommand("SELECT 1",c,tx);var aborted=await Assert.ThrowsAsync<PostgresException>(()=>probe.ExecuteScalarAsync());Assert.Equal("25P02",aborted.SqlState);
    }

    [Fact]
    public async Task NoPlaintextOrSecretInDatabaseOrCapturedLogs()
    {
        const string payloadCanary="synthetic-action-payload-canary-619";const string secretCanary="synthetic-action-secret-canary-831";
        var connection=Guid.NewGuid();await Seed(connection);var fixture=new DirectActionTransitFixture();await fixture.InitializeAsync();
        using var provider=new CapturedProvider();using var loggerFactory=LoggerFactory.Create(builder=>builder.SetMinimumLevel(LogLevel.Debug).AddProvider(provider));
        var builder=new NpgsqlDataSourceBuilder(db.MigrationConnectionString);builder.UseLoggerFactory(loggerFactory);await using var source=builder.Build();
        try
        {
            var transit=new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity);var outbox=new DirectActionOutbox(transit);
            var bytes=System.Text.Encoding.UTF8.GetBytes(payloadCanary+":"+secretCanary);
            var prepared=await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,bytes,default);Assert.True(prepared.Success);
            await using var c=await source.OpenConnectionAsync();await using(var tx=await c.BeginTransactionAsync())
            {await SetTenant(c,tx,tenant);var accepted=await outbox.EnqueueAsync(c,tx,prepared.Intent!,default);Assert.Equal("created",accepted.Status);await tx.CommitAsync();}
            await using(var tx=await c.BeginTransactionAsync())
            {
                await SetTenant(c,tx,tenant);
                await using var q=new NpgsqlCommand("SELECT row_to_json(a)::text FROM integration.direct_action_outbox a WHERE (tenant_id,id)=($1,$2)",c,tx);q.Parameters.AddWithValue(tenant);q.Parameters.AddWithValue(prepared.Intent!.ActionId);
                var persisted=Assert.IsType<string>(await q.ExecuteScalarAsync());Assert.DoesNotContain(payloadCanary,persisted);Assert.DoesNotContain(secretCanary,persisted);
                var conflictIntent=new DirectActionIntent(tenant,connection,1,1,prepared.Intent.OperationId,Guid.NewGuid(),null,null,Enumerable.Repeat((byte)1,32).ToArray(),prepared.Intent.Ciphertext);
                var conflict=await outbox.EnqueueAsync(c,tx,conflictIntent,default);Assert.Equal("conflict",conflict.Status);
                Assert.DoesNotContain(payloadCanary,conflict.ToString());Assert.DoesNotContain(secretCanary,conflict.ToString());
            }
            Assert.NotEmpty(provider.Messages);var logs=string.Join("\n",provider.Messages);Assert.DoesNotContain(payloadCanary,logs);Assert.DoesNotContain(secretCanary,logs);
            Assert.DoesNotContain(payloadCanary,prepared.ToString());Assert.DoesNotContain(secretCanary,prepared.Intent!.ToString());
        }
        finally {await fixture.DisposeAsync();}
    }
    private sealed class CapturedProvider : ILoggerProvider
    {
        internal ConcurrentQueue<string> Messages {get;}=new();
        public ILogger CreateLogger(string categoryName)=>new CapturedLogger(Messages);
        public void Dispose() { }
        private sealed class CapturedLogger(ConcurrentQueue<string> messages):ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState:notnull=>null;
            public bool IsEnabled(LogLevel level)=>true;
            public void Log<TState>(LogLevel level,EventId id,TState state,Exception? ex,Func<TState,Exception?,string> formatter)=>messages.Enqueue(formatter(state,ex));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V1AndFiniteV2ActionsNeverAcquirePermanentAttestation(bool finite)
    {
        var connection=Guid.NewGuid(); await Seed(connection,idempotent:finite);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using var tx=await c.BeginTransactionAsync(); await SetTenant(c,tx,tenant);
        var action=Guid.NewGuid(); Assert.Equal("created",(await Enqueue(c,tx,tenant,connection,Guid.NewGuid(),action,new byte[32])).status);
        await using var read=new NpgsqlCommand("SELECT permanent_dedup_v1 FROM integration.direct_action_outbox WHERE (tenant_id,id)=($1,$2)",c,tx);
        read.Parameters.AddWithValue(tenant);read.Parameters.AddWithValue(action);
        Assert.Equal(false,await read.ExecuteScalarAsync());
    }

    [Fact]
    public async Task PermanentAttestationIsPinnedAtInsertAndCannotBeAltered()
    {
        var connection = Guid.NewGuid(); await Seed(connection, permanent: true);
        await using var c = new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using var tx = await c.BeginTransactionAsync(); await SetTenant(c, tx, tenant);
        // This test-only override exercises the future pin while the runtime release gate stays closed.
        await using (var open = new NpgsqlCommand("ALTER TABLE integration.direct_action_outbox DISABLE TRIGGER fence_permanent_dedup_until_ready", c, tx)) await open.ExecuteNonQueryAsync();
        var id = Guid.NewGuid(); Assert.Equal("created", (await Enqueue(c,tx,tenant,connection,Guid.NewGuid(),id,new byte[32])).status);
        await using (var read = new NpgsqlCommand("SELECT permanent_dedup_v1 FROM integration.direct_action_outbox WHERE (tenant_id,id)=($1,$2)",c,tx))
        { read.Parameters.AddWithValue(tenant); read.Parameters.AddWithValue(id); Assert.Equal(true, await read.ExecuteScalarAsync()); }
        await using var update = new NpgsqlCommand("UPDATE integration.direct_action_outbox SET permanent_dedup_v1=false WHERE (tenant_id,id)=($1,$2)",c,tx);
        update.Parameters.AddWithValue(tenant); update.Parameters.AddWithValue(id);
        var error = await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteNonQueryAsync());
        Assert.Equal("DIRECT_ACTION_PERMANENT_SNAPSHOT_IMMUTABLE",error.MessageText);
    }

    private async Task Seed(Guid connection, bool idempotent=false, bool permanent=false)
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync(); await using var tx=await c.BeginTransactionAsync(); await SetTenant(c,tx,tenant);
        const string sql="""
          INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'synthetic','https://example.test','active');
          INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/receive','/email','{}','{}');
          INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active');
          """;
        var fixtureSql=idempotent ? sql.Replace("email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/receive','/email','{}','{}')", "email_pointer,input_schema,output_schema,delivery_guarantee,completion_guarantee,dedup_retention_seconds) VALUES($1,$2,1,'POST','/receive','/email','{}','{}','receiver_idempotent','synchronous_effect',86400)") : sql;
        if(permanent) fixtureSql=fixtureSql.Replace("email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/receive','/email','{}','{}')", "email_pointer,input_schema,output_schema,permanent_dedup_v1) VALUES($1,$2,1,'POST','/receive','/email','{}','{}',true)");
        foreach(var part in fixtureSql.Split(';',StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) { await using var seed=new NpgsqlCommand(part,c,tx); seed.Parameters.AddWithValue(tenant); seed.Parameters.AddWithValue(connection); if(part.Contains("$3")) seed.Parameters.AddWithValue(Guid.NewGuid()); await seed.ExecuteNonQueryAsync(); }
        await using(var exists=new NpgsqlCommand("SELECT to_regprocedure('platform.set_direct_action_grant(uuid,uuid,integer,boolean,uuid)') IS NOT NULL",c,tx))
        if((bool)(await exists.ExecuteScalarAsync())!) {await using var grant=new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx);grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(connection);grant.Parameters.AddWithValue(Guid.NewGuid());await grant.ExecuteNonQueryAsync();}
        await tx.CommitAsync();
    }
    private static async Task SetTenant(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenantId)
    { await using var command=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx);command.Parameters.AddWithValue(tenantId.ToString());await command.ExecuteNonQueryAsync(); }
    private static async Task<(string status,Guid? id)> Enqueue(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenantId,Guid connection,Guid operation,Guid action,byte[] hash)
    {
        await using var command=new NpgsqlCommand("SELECT status,action_id FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",c,tx);
        foreach(var v in new object[]{tenantId,connection,operation,action,hash})command.Parameters.AddWithValue(v);
        await using var reader=await command.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());return(reader.GetString(0),reader.IsDBNull(1)?null:reader.GetGuid(1));
    }
}
