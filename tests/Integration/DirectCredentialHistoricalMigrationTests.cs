using System.Net;
using System.Text.Json;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectCredentialHistoricalMigrationTests() : DefinitionEndpointFixture(durableCommits: true, initialMigration: "20261201050000_DirectConnectionMemberReads")
{
    private async Task<Guid> CreateDraft()
    {
        await using var c = new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using var cmd = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true), platform.create_direct_connection($2,'Trading','https://api.example.test',$3,'owner','historical-test')", c, tx);
        cmd.Parameters.AddWithValue(tenant.ToString()); cmd.Parameters.AddWithValue(tenant); cmd.Parameters.AddWithValue(Issuer);
        await using var reader = await cmd.ExecuteReaderAsync(); Assert.True(await reader.ReadAsync()); var id = reader.GetGuid(1);
        await reader.DisposeAsync(); await tx.CommitAsync(); return id;
    }

    private async Task GrantHistoricalCredentialFunctions(NpgsqlConnection c)
    {
        await using var grant = new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION platform.reserve_direct_credential(uuid,uuid,text,uuid,bytea,bigint,text,text,text) TO {Integration.Fixtures.PostgresFixture.Quote(db.ApplicationRole)}", c);
        await grant.ExecuteNonQueryAsync();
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
    public async Task PollDetailsUpgradePreservesExistingGrantAndRollbackPreservesOldFunction()
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        var options=new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options;
        await using var context=new PlatformDbContext(options);
        var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201057000_DirectWorkerTenantSource");
        await using (var grant = new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION platform.poll_direct_credential(uuid,uuid,uuid,text,text), platform.list_direct_credentials(uuid,uuid,text,text) TO {Integration.Fixtures.PostgresFixture.Quote(db.ApplicationRole)}", c)) await grant.ExecuteNonQueryAsync();
        await migrator.MigrateAsync("20261201061000_DirectProbeRevocationFence");
        await using (var check=new NpgsqlCommand("SELECT has_function_privilege($1,'platform.poll_direct_credential_details(uuid,uuid,uuid,text,text)','EXECUTE'),has_function_privilege('public','platform.poll_direct_credential_details(uuid,uuid,uuid,text,text)','EXECUTE'),has_function_privilege($1,'platform.read_direct_credential_test(uuid,uuid,text,bigint,text,text)','EXECUTE'),has_function_privilege('public','platform.read_direct_credential_test(uuid,uuid,text,bigint,text,text)','EXECUTE'),has_function_privilege($1,'platform.admit_direct_credential_test(uuid,uuid,text,text)','EXECUTE'),has_function_privilege('public','platform.admit_direct_credential_test(uuid,uuid,text,text)','EXECUTE')",c))
        {
            check.Parameters.AddWithValue(db.ApplicationRole); await using var row=await check.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync()); Assert.True(row.GetBoolean(0)); Assert.False(row.GetBoolean(1)); Assert.True(row.GetBoolean(2)); Assert.False(row.GetBoolean(3)); Assert.True(row.GetBoolean(4)); Assert.False(row.GetBoolean(5));
        }
        await using (var check=new NpgsqlCommand("SELECT has_table_privilege($1,'integration.direct_credential_test_limits','SELECT,INSERT,UPDATE,DELETE'),has_table_privilege('public','integration.direct_credential_test_limits','SELECT,INSERT,UPDATE,DELETE')",c))
        { check.Parameters.AddWithValue(db.ApplicationRole); await using var row=await check.ExecuteReaderAsync(); Assert.True(await row.ReadAsync()); Assert.False(row.GetBoolean(0)); Assert.False(row.GetBoolean(1)); }
        await using (var check=new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_catalog.pg_trigger WHERE tgrelid='integration.direct_credential_bindings'::regclass AND tgname='direct_probe_revocation_fence' AND tgenabled='O')",c))
            Assert.True((bool)(await check.ExecuteScalarAsync())!);
        await migrator.MigrateAsync("20261201057000_DirectWorkerTenantSource");
        await using (var check=new NpgsqlCommand("SELECT to_regprocedure('platform.poll_direct_credential_details(uuid,uuid,uuid,text,text)') IS NULL, to_regprocedure('platform.poll_direct_credential(uuid,uuid,uuid,text,text)') IS NOT NULL, to_regprocedure('platform.read_direct_credential_test(uuid,uuid,text,bigint,text,text)') IS NULL, to_regprocedure('platform.admit_direct_credential_test(uuid,uuid,text,text)') IS NULL, to_regprocedure('integration.fence_direct_probe_revocation()') IS NULL",c))
        { await using var row=await check.ExecuteReaderAsync(); Assert.True(await row.ReadAsync()); Assert.True(row.GetBoolean(0)); Assert.True(row.GetBoolean(1)); Assert.True(row.GetBoolean(2)); Assert.True(row.GetBoolean(3)); Assert.True(row.GetBoolean(4)); }
        await migrator.MigrateAsync();
        await DatabaseRoleGrants.ApplyAsync(c,db.ApplicationRole,default);
    }

    [Fact]
    public async Task UpgradePreservesDraftAndDowngradeFencesCredentialHistory()
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        var options=new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options;
        await using var context=new PlatformDbContext(options);
        var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201050000_DirectConnectionMemberReads");
        var id=await CreateDraft();
        await migrator.MigrateAsync("20261201053000_DirectCredentialGrantAuthority");
        await GrantHistoricalCredentialFunctions(c);
        var reserved=await Reserve(tenant,id,"owner","inbound-hmac",Guid.NewGuid(),new byte[32]);
        Assert.Equal("reserved",reserved.Status);
        var error=await Assert.ThrowsAsync<PostgresException>(()=>migrator.MigrateAsync("20261201050000_DirectConnectionMemberReads"));
        Assert.Equal("DIRECT_CREDENTIAL_ROLLBACK_UNSAFE",error.MessageText);
        Assert.Equal(1,await Count("integration.direct_connections",tenant));
    }

    [Theory]
    [InlineData("TABLES", "SELECT", "integration")]
    [InlineData("FUNCTIONS", "EXECUTE", "platform")]
    public async Task UpgradeRejectsNamedDefaultGrantsAtomically(string kind,string privilege,string schema)
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        var options=new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options;
        await using var context=new PlatformDbContext(options);var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201050000_DirectConnectionMemberReads");
        var role="direct_default_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(db.AdminConnectionString);await admin.OpenAsync();
        await using(var create=new NpgsqlCommand($"CREATE ROLE \"{role}\" NOLOGIN",admin)) await create.ExecuteNonQueryAsync();
        await using(var grant=new NpgsqlCommand($"ALTER DEFAULT PRIVILEGES IN SCHEMA {schema} GRANT {privilege} ON {kind} TO \"{role}\"",c)) await grant.ExecuteNonQueryAsync();
        try
        {
            var error=await Assert.ThrowsAsync<PostgresException>(()=>migrator.MigrateAsync());
            Assert.Equal("DIRECT_CREDENTIAL_ACL_INVALID",error.MessageText);
            await using var check=new NpgsqlCommand("SELECT to_regclass('integration.direct_credential_operations') IS NULL",c);
            Assert.Equal(true,await check.ExecuteScalarAsync());
        }
        finally
        {
            await using var revoke=new NpgsqlCommand($"ALTER DEFAULT PRIVILEGES IN SCHEMA {schema} REVOKE {privilege} ON {kind} FROM \"{role}\"",c);
            await revoke.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task ExistingLedgerWithoutVersionAndWithOperationsBlocksUpgrade()
    {
        var id=await CreateDraft();
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        var options=new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options;
        await using var context=new PlatformDbContext(options);var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201051000_DirectCredentialLedger");
        await GrantHistoricalCredentialFunctions(c);
        await using(var drop=new NpgsqlCommand("ALTER TABLE integration.direct_credential_operations DROP COLUMN expected_version",c)) await drop.ExecuteNonQueryAsync();
        await using(var tx=await c.BeginTransactionAsync())
        {
            await using(var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx)) {set.Parameters.AddWithValue(tenant.ToString());await set.ExecuteNonQueryAsync();}
            await using var seed=new NpgsqlCommand("INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint) VALUES($1,$2,$3,$4,'owner','inbound-hmac',$5)",c,tx);
            foreach(object value in new object[]{tenant,id,Guid.NewGuid(),Issuer,new byte[32]})seed.Parameters.Add(new NpgsqlParameter{Value=value});
            await seed.ExecuteNonQueryAsync();await tx.CommitAsync();
        }
        var error=await Assert.ThrowsAsync<PostgresException>(()=>migrator.MigrateAsync());
        Assert.Equal("DIRECT_CREDENTIAL_UPGRADE_REVIEW_REQUIRED",error.MessageText);
        Assert.Equal(1,await Count("integration.direct_credential_operations",tenant));
    }

    [Fact]
    public async Task ExistingEmptyLedgerUpgradeRevokesGrantUntilConfiguredApplicationRoleIsRegranted()
    {
        var id=await CreateDraft();
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        var options=new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options;
        await using var context=new PlatformDbContext(options);var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201051000_DirectCredentialLedger");
        await GrantHistoricalCredentialFunctions(c);
        await using(var drop=new NpgsqlCommand("ALTER TABLE integration.direct_credential_operations DROP COLUMN expected_version",c)) await drop.ExecuteNonQueryAsync();
        await migrator.MigrateAsync();
        var denied = await Assert.ThrowsAsync<PostgresException>(() => Reserve(tenant,id,"owner","inbound-hmac",Guid.NewGuid(),new byte[32]));
        Assert.Equal("42501", denied.SqlState);
        await DatabaseRoleGrants.ApplyAsync(c,db.ApplicationRole,default);
        var result=await Reserve(tenant,id,"owner","inbound-hmac",Guid.NewGuid(),new byte[32]);
        Assert.Equal("reserved",result.Status);Assert.NotNull(result.Operation);
    }

    [Fact]
    public async Task ExistingLedgerWithUnexpectedNamedTableGrantBlocksUpgrade()
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        var options=new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options;
        await using var context=new PlatformDbContext(options);var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201051000_DirectCredentialLedger");
        await GrantHistoricalCredentialFunctions(c);
        var role="ledger_extra_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(db.AdminConnectionString);await admin.OpenAsync();
        await using(var create=new NpgsqlCommand($"CREATE ROLE \"{role}\" NOLOGIN",admin)) await create.ExecuteNonQueryAsync();
        await using(var grant=new NpgsqlCommand($"GRANT SELECT ON integration.direct_credential_operations TO \"{role}\"",c)) await grant.ExecuteNonQueryAsync();
        var error=await Assert.ThrowsAsync<PostgresException>(()=>migrator.MigrateAsync());
        Assert.Equal("DIRECT_CREDENTIAL_ACL_INVALID",error.MessageText);
    }

    [Fact]
    public async Task ExistingLedgerRejectsRoleInheritingApplicationFunctionGrants()
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        var options=new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options;
        await using var context=new PlatformDbContext(options);var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201051000_DirectCredentialLedger");
        await GrantHistoricalCredentialFunctions(c);
        var role="ledger_inherit_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(db.AdminConnectionString);await admin.OpenAsync();
        await using(var create=new NpgsqlCommand($"CREATE ROLE \"{role}\" NOLOGIN",admin)) await create.ExecuteNonQueryAsync();
        await using(var grant=new NpgsqlCommand($"GRANT {Integration.Fixtures.PostgresFixture.Quote(db.ApplicationRole)} TO \"{role}\"",admin)) await grant.ExecuteNonQueryAsync();
        var error=await Assert.ThrowsAsync<PostgresException>(()=>migrator.MigrateAsync());
        Assert.Equal("DIRECT_CREDENTIAL_ACL_INVALID",error.MessageText);
    }

    [Fact]
    public async Task UpgradeRevokesUnexpectedFunctionGranteeEvenWhenItCanCreateConnections()
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        var options=new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options;
        await using var context=new PlatformDbContext(options);var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201051000_DirectCredentialLedger");
        await GrantHistoricalCredentialFunctions(c);
        var role="ledger_named_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(db.AdminConnectionString);await admin.OpenAsync();
        await using(var create=new NpgsqlCommand($"CREATE ROLE \"{role}\" NOLOGIN",admin)) await create.ExecuteNonQueryAsync();
        await using(var grant=new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION platform.create_direct_connection(uuid,text,text,text,text,text),platform.reserve_direct_credential(uuid,uuid,text,uuid,bytea,bigint,text,text,text) TO \"{role}\"",c)) await grant.ExecuteNonQueryAsync();
        await migrator.MigrateAsync();
        await using var check=new NpgsqlCommand("SELECT has_function_privilege($1,'platform.reserve_direct_credential(uuid,uuid,text,uuid,bytea,bigint,text,text,text)','EXECUTE')",c);
        check.Parameters.AddWithValue(role);
        Assert.Equal(false,await check.ExecuteScalarAsync());
        // The migrator subsequently grants only the configured application login.
        await DatabaseRoleGrants.ApplyAsync(c,db.ApplicationRole,default);
        var id=await CreateDraft();
        Assert.Equal("reserved",(await Reserve(tenant,id,"owner","inbound-hmac",Guid.NewGuid(),new byte[32])).Status);
    }

    [Fact]
    public async Task Applied520GetsForwardFixWithoutTrustingOtherFunctionGrants()
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();
        var options=new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options;
        await using var context=new PlatformDbContext(options);var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201052000_DirectCredentialLedgerHardening");
        await GrantHistoricalCredentialFunctions(c);
        var role="ledger_forward_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(db.AdminConnectionString);await admin.OpenAsync();
        await using(var create=new NpgsqlCommand($"CREATE ROLE \"{role}\" NOLOGIN",admin)) await create.ExecuteNonQueryAsync();
        await using(var grant=new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION platform.create_direct_connection(uuid,text,text,text,text,text),platform.reserve_direct_credential(uuid,uuid,text,uuid,bytea,bigint,text,text,text) TO \"{role}\"",c)) await grant.ExecuteNonQueryAsync();
        await migrator.MigrateAsync();
        await using var check=new NpgsqlCommand("SELECT has_function_privilege($1,'platform.reserve_direct_credential(uuid,uuid,text,uuid,bytea,bigint,text,text,text)','EXECUTE')",c);
        check.Parameters.AddWithValue(role);Assert.Equal(false,await check.ExecuteScalarAsync());
        var id=await CreateDraft();
        var denied=await Assert.ThrowsAsync<PostgresException>(()=>Reserve(tenant,id,"owner","inbound-hmac",Guid.NewGuid(),new byte[32]));
        Assert.Equal("42501",denied.SqlState);
        await DatabaseRoleGrants.ApplyAsync(c,db.ApplicationRole,default);
        Assert.Equal("reserved",(await Reserve(tenant,id,"owner","inbound-hmac",Guid.NewGuid(),new byte[32])).Status);
    }

}
