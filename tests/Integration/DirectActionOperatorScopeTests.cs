using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Integration.Fixtures;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class DirectActionOperatorScopeTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task TenantBoundOperatorChangesScopeWithAuditedIdentityAndCannotSpoofTenant()
    {
        var role = "scope_operator_" + Guid.NewGuid().ToString("N");
        var worker = "scope_worker_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        {
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin, $"CREATE ROLE {PostgresFixture.Quote(role)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; CREATE ROLE {PostgresFixture.Quote(worker)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(role)}, {PostgresFixture.Quote(worker)}");
        }
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();
            await PostgresFixture.ExecuteAsync(owner, $"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(worker)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(worker)}; GRANT SELECT ON integration.direct_action_outbox TO {PostgresFixture.Quote(worker)}");
            await PostgresFixture.ExecuteAsync(owner, $"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(role)}; GRANT EXECUTE ON FUNCTION platform.set_direct_action_worker_scope(uuid,text,boolean,uuid) TO {PostgresFixture.Quote(role)}");
            await using var tx = await owner.BeginTransactionAsync();
            await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", owner, tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
            await using (var seed = new NpgsqlCommand("INSERT INTO integration.direct_action_scope_operator(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2", owner, tx)) { seed.Parameters.AddWithValue(tenant); seed.Parameters.AddWithValue(role); await seed.ExecuteNonQueryAsync(); }
            await tx.CommitAsync();
        }
        var cs = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = role, Password = password }.ConnectionString;
        await using var op = new NpgsqlConnection(cs); await op.OpenAsync();
        async Task Set(Guid selected, bool enabled, Guid correlation)
        {
            await using var tx = await op.BeginTransactionAsync();
            await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", op, tx)) { set.Parameters.AddWithValue(selected.ToString()); await set.ExecuteNonQueryAsync(); }
            await using (var cmd = new NpgsqlCommand("SELECT platform.set_direct_action_worker_scope($1,$2,$3,$4)", op, tx)) { cmd.Parameters.AddWithValue(selected); cmd.Parameters.AddWithValue(worker); cmd.Parameters.AddWithValue(enabled); cmd.Parameters.AddWithValue(correlation); await cmd.ExecuteNonQueryAsync(); }
            await tx.CommitAsync();
        }
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, $"ALTER ROLE {PostgresFixture.Quote(worker)} CREATEROLE"); }
        var unsafeWorker = await Assert.ThrowsAsync<PostgresException>(() => Set(tenant, true, Guid.NewGuid())); Assert.Equal("22023", unsafeWorker.SqlState);
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, $"ALTER ROLE {PostgresFixture.Quote(worker)} NOCREATEROLE"); }
        var broadWorker = await Assert.ThrowsAsync<PostgresException>(() => Set(tenant, true, Guid.NewGuid())); Assert.Equal("22023", broadWorker.SqlState);
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        { await owner.OpenAsync(); await PostgresFixture.ExecuteAsync(owner, $"REVOKE SELECT ON integration.direct_action_outbox FROM {PostgresFixture.Quote(worker)}"); }
        var correlation = Guid.NewGuid();
        await Set(tenant, true, correlation);
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        { await owner.OpenAsync(); await PostgresFixture.ExecuteAsync(owner, $"GRANT SELECT ON integration.direct_action_outbox TO {PostgresFixture.Quote(worker)}"); }
        var workerCs = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = worker, Password = password }.ConnectionString;
        await using (var login = new NpgsqlConnection(workerCs))
        {
            await login.OpenAsync(); await using var workerTx = await login.BeginTransactionAsync();
            await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", login, workerTx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
            await using var claim = new NpgsqlCommand("SELECT * FROM platform.claim_direct_action($1,'worker',30)", login, workerTx); claim.Parameters.AddWithValue(tenant);
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => claim.ExecuteNonQueryAsync())).SqlState);
        }
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        { await owner.OpenAsync(); await PostgresFixture.ExecuteAsync(owner, $"REVOKE SELECT ON integration.direct_action_outbox FROM {PostgresFixture.Quote(worker)}"); }
        var denied = await Assert.ThrowsAsync<PostgresException>(() => Set(other, true, Guid.NewGuid())); Assert.Equal("42501", denied.SqlState);
        await using (var forbidden = new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_worker_authority", op))
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => forbidden.ExecuteScalarAsync())).SqlState);
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, $"ALTER ROLE {PostgresFixture.Quote(worker)} NOLOGIN"); }
        await using (var blocker = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await blocker.OpenAsync(); await using var blockTx = await blocker.BeginTransactionAsync();
            await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", blocker, blockTx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
            await using (var hold = new NpgsqlCommand("SELECT 1 FROM integration.direct_action_worker_authority WHERE tenant_id=$1 AND login_name=$2 FOR SHARE", blocker, blockTx)) { hold.Parameters.AddWithValue(tenant); hold.Parameters.AddWithValue(worker); Assert.NotNull(await hold.ExecuteScalarAsync()); }
            var revoke = Set(tenant, false, Guid.NewGuid());
            await Task.Delay(250); Assert.False(revoke.IsCompleted);
            await blockTx.CommitAsync(); await revoke.WaitAsync(TimeSpan.FromSeconds(10));
        }
        await using var check = new NpgsqlConnection(db.MigrationConnectionString); await check.OpenAsync();
        await using var transaction = await check.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", check, transaction)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
        await using var query = new NpgsqlCommand("SELECT (SELECT active FROM integration.direct_action_worker_authority WHERE tenant_id=$1 AND login_name=$2), (SELECT count(*) FROM integration.direct_action_scope_audit WHERE tenant_id=$1 AND actor_name=$3), (SELECT count(*) FROM integration.direct_action_scope_audit WHERE tenant_id=$1 AND correlation_id=$4 AND active)", check, transaction);
        query.Parameters.AddWithValue(tenant); query.Parameters.AddWithValue(worker); query.Parameters.AddWithValue(role); query.Parameters.AddWithValue(correlation);
        await using var reader = await query.ExecuteReaderAsync(); Assert.True(await reader.ReadAsync()); Assert.False(reader.GetBoolean(0)); Assert.Equal(2L, reader.GetInt64(1)); Assert.Equal(1L, reader.GetInt64(2));
        await reader.DisposeAsync(); await transaction.CommitAsync();
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, $"ALTER ROLE {PostgresFixture.Quote(worker)} LOGIN"); }
        await using (var blockAudit = new NpgsqlCommand("ALTER TABLE integration.direct_action_scope_audit ADD CONSTRAINT reject_new_scope_audit CHECK (false) NOT VALID", check)) await blockAudit.ExecuteNonQueryAsync();
        Assert.Equal("23514", (await Assert.ThrowsAsync<PostgresException>(() => Set(tenant, true, Guid.NewGuid()))).SqlState);
        await using var verifyTx = await check.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", check, verifyTx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
        await using var verify = new NpgsqlCommand("SELECT active FROM integration.direct_action_worker_authority WHERE tenant_id=$1 AND login_name=$2", check, verifyTx);
        verify.Parameters.AddWithValue(tenant); verify.Parameters.AddWithValue(worker); Assert.Equal(false, await verify.ExecuteScalarAsync());
        await verifyTx.CommitAsync();
        var options = new DbContextOptionsBuilder<Platform.Infrastructure.Persistence.PlatformDbContext>().UseNpgsql(check, p => p.MigrationsHistoryTable(Platform.Infrastructure.Persistence.PlatformDbContext.HistoryTable, Platform.Infrastructure.Persistence.PlatformDbContext.HistorySchema)).Options;
        await using var context = new Platform.Infrastructure.Persistence.PlatformDbContext(options);
        var listRollback = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261201089400_DirectActionScopeEnforce"));
        Assert.Equal("DIRECT_ACTION_LIST_ROLLBACK_UNSAFE", listRollback.MessageText);
        var applicationLogin = new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString).Username!;
        await PostgresFixture.ExecuteAsync(check, $"REVOKE EXECUTE ON FUNCTION platform.list_direct_actions(uuid,uuid,integer,text,text) FROM {PostgresFixture.Quote(applicationLogin)}");
        var rollback = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261201089200_DirectActionPermanentEnable"));
        Assert.Equal("DIRECT_ACTION_SCOPE_ENFORCE_ROLLBACK_UNSAFE", rollback.MessageText);
    }
}

public sealed class DirectActionOperatorScopeCommandTests
{
    [Fact]
    public async Task ScopeCommandRejectsInvalidInputAndNonTlsDatabaseWithoutPrintingSecret()
    {
        var invalid = await MigratorProcess.RunAsync(null, null, arguments: ["action-worker-scope", "invalid", "worker", "enable"], provisionOperator: true);
        Assert.Equal(1, invalid.ExitCode);
        using (var error = System.Text.Json.JsonDocument.Parse(invalid.StandardError))
            Assert.Equal("DIRECT_ACTION_SCOPE_ARGUMENT_INVALID", error.RootElement.GetProperty("reasonToken").GetString());
        var dir = Directory.CreateTempSubdirectory("scope-cli-");
        File.SetUnixFileMode(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var file = Path.Combine(dir.FullName, "db");
            const string marker = "not-a-real-password-marker";
            await File.WriteAllTextAsync(file, $"Host=localhost;Database=test;Username=operator;Password={marker};SSL Mode=Disable");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var result = await MigratorProcess.RunAsync(null, null,
                arguments: ["action-worker-scope", Guid.NewGuid().ToString("D"), "worker", "enable"],
                environment: new Dictionary<string,string?> { ["Provision__DatabaseFile"] = file }, provisionOperator: true);
            Assert.Equal(1, result.ExitCode);
            using var diagnostic = System.Text.Json.JsonDocument.Parse(result.StandardError);
            Assert.Equal("DIRECT_ACTION_SCOPE_CONFIGURATION_INVALID", diagnostic.RootElement.GetProperty("reasonToken").GetString());
            Assert.DoesNotContain(marker, result.StandardError); Assert.DoesNotContain(marker, result.StandardOutput);
        }
        finally { dir.Delete(recursive: true); }
    }
}

public sealed class DirectActionOperatorScopeTlsProcessTests
{
    [Fact]
    public async Task ScopeProcessUsesTlsAndRecordsAuthenticatedOperator()
    {
        await using var tls = await DirectActionHostedTlsFixture.StartAsync();
        var tenant = Guid.NewGuid(); var role = "scope_op_" + Guid.NewGuid().ToString("N");
        var worker = "scope_worker_" + Guid.NewGuid().ToString("N"); var migration = "scope_mig_" + Guid.NewGuid().ToString("N");
        var database = "scope_db_" + Guid.NewGuid().ToString("N"); var password = Guid.NewGuid().ToString("N"); var migrationPassword = Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(tls.ContainerConnectionString))
        {
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin, $"CREATE ROLE {PostgresFixture.Quote(role)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; CREATE ROLE {PostgresFixture.Quote(worker)} LOGIN NOSUPERUSER NOBYPASSRLS; CREATE ROLE {PostgresFixture.Quote(migration)} LOGIN PASSWORD '{migrationPassword}' NOSUPERUSER NOBYPASSRLS");
            await PostgresFixture.ExecuteAsync(admin, $"CREATE DATABASE {PostgresFixture.Quote(database)}");
            await PostgresFixture.ExecuteAsync(admin, $"REVOKE ALL ON DATABASE {PostgresFixture.Quote(database)} FROM PUBLIC; GRANT CONNECT, CREATE ON DATABASE {PostgresFixture.Quote(database)} TO {PostgresFixture.Quote(migration)}; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(database)} TO {PostgresFixture.Quote(role)}");
        }
        var root = new NpgsqlConnectionStringBuilder(tls.ContainerConnectionString) { Database = database };
        await using (var admin = new NpgsqlConnection(root.ConnectionString)) { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, "REVOKE ALL ON SCHEMA public FROM PUBLIC"); }
        var ownerString = new NpgsqlConnectionStringBuilder(root.ConnectionString) { Username = migration, Password = migrationPassword }.ConnectionString;
        await using (var owner = new NpgsqlConnection(ownerString))
        {
            await owner.OpenAsync();
            var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Platform.Infrastructure.Persistence.PlatformDbContext>().UseNpgsql(owner, p => p.MigrationsHistoryTable(Platform.Infrastructure.Persistence.PlatformDbContext.HistoryTable, Platform.Infrastructure.Persistence.PlatformDbContext.HistorySchema)).Options;
            await using var context = new Platform.Infrastructure.Persistence.PlatformDbContext(options); await context.Database.MigrateAsync();
            await PostgresFixture.ExecuteAsync(owner, $"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(role)}, {PostgresFixture.Quote(worker)}; GRANT EXECUTE ON FUNCTION platform.set_direct_action_worker_scope(uuid,text,boolean,uuid) TO {PostgresFixture.Quote(role)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(worker)}");
            await using var transaction = await owner.BeginTransactionAsync();
            await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", owner, transaction)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
            await using (var seedTenant = new NpgsqlCommand("INSERT INTO platform.tenants VALUES($1,'A','active',now())", owner, transaction)) { seedTenant.Parameters.AddWithValue(tenant); await seedTenant.ExecuteNonQueryAsync(); }
            await using (var seed = new NpgsqlCommand("INSERT INTO integration.direct_action_scope_operator(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2", owner, transaction)) { seed.Parameters.AddWithValue(tenant); seed.Parameters.AddWithValue(role); await seed.ExecuteNonQueryAsync(); }
            await transaction.CommitAsync();
        }
        var workerDb = new NpgsqlConnectionStringBuilder(root.ConnectionString) { Host = "localhost", Username = role, Password = password, SslMode = SslMode.VerifyFull, RootCertificate = tls.TrustedCa };
        var file = Path.Combine(tls.DirectoryPath, "operator-db"); await File.WriteAllTextAsync(file, workerDb.ConnectionString); File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var result = await MigratorProcess.RunAsync(null, null, arguments: ["action-worker-scope", tenant.ToString("D"), worker, "enable"], environment: new Dictionary<string,string?> { ["Provision__DatabaseFile"] = file }, provisionOperator: true);
        Assert.Equal(0, result.ExitCode); Assert.DoesNotContain(password, result.StandardError); Assert.DoesNotContain(password, result.StandardOutput);
        using var output = System.Text.Json.JsonDocument.Parse(result.StandardOutput);
        Assert.Equal("enabled", output.RootElement.GetProperty("status").GetString()); var correlation = output.RootElement.GetProperty("correlationId").GetGuid();
        await using var check = new NpgsqlConnection(ownerString); await check.OpenAsync(); await using var tx = await check.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", check, tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
        await using var query = new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_scope_audit WHERE tenant_id=$1 AND actor_name=$2 AND worker_name=$3 AND active AND correlation_id=$4", check, tx);
        query.Parameters.AddWithValue(tenant); query.Parameters.AddWithValue(role); query.Parameters.AddWithValue(worker); query.Parameters.AddWithValue(correlation);
        Assert.Equal(1L, await query.ExecuteScalarAsync());
    }
}

public sealed class DirectActionLegacyScopeUpgradeTests
{
    [Fact]
    public async Task ScopeOperatorHistoricalRollbackStillRefuses()
    {
        await using var legacy = new LegacyActionDatabase();
        await legacy.StartAsync("20261201089300_DirectActionScopeOperator");
        var error = await Assert.ThrowsAsync<PostgresException>(() => legacy.Migrator.MigrateAsync("20261201089200_DirectActionPermanentEnable"));
        Assert.Equal("DIRECT_ACTION_SCOPE_ROLLBACK_UNSAFE", error.MessageText);
    }

    [Fact]
    public async Task UpgradeRejectsBroadLegacyWorkerAndPreservesOpenWork()
    {
        await using var legacy = new LegacyActionDatabase();
        await legacy.StartAsync("20261201089200_DirectActionPermanentEnable");
        var action = Guid.NewGuid(); var connection = Guid.NewGuid();
        await using (var seedTx = await legacy.Owner.BeginTransactionAsync())
        {
            await using (var tenant = new NpgsqlCommand("INSERT INTO platform.tenants VALUES($1,'legacy','active',now())", legacy.Owner, seedTx)) { tenant.Parameters.AddWithValue(legacy.TenantId); await tenant.ExecuteNonQueryAsync(); }
            await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", legacy.Owner, seedTx)) { set.Parameters.AddWithValue(legacy.TenantId.ToString()); await set.ExecuteNonQueryAsync(); }
            foreach (var sql in new[] { "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'legacy','https://example.test','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/receive','/email','{}','{}')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')" })
            { await using var cmd = new NpgsqlCommand(sql, legacy.Owner, seedTx); cmd.Parameters.AddWithValue(legacy.TenantId); cmd.Parameters.AddWithValue(connection); await cmd.ExecuteNonQueryAsync(); }
            await using (var grant = new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)", legacy.Owner, seedTx)) { grant.Parameters.AddWithValue(legacy.TenantId); grant.Parameters.AddWithValue(connection); grant.Parameters.AddWithValue(Guid.NewGuid()); await grant.ExecuteNonQueryAsync(); }
            await using (var enqueue = new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')", legacy.Owner, seedTx)) { foreach (var value in new object[] { legacy.TenantId, connection, Guid.NewGuid(), action, new byte[32] }) enqueue.Parameters.AddWithValue(value); Assert.Equal("created", await enqueue.ExecuteScalarAsync()); }
            await seedTx.CommitAsync();
        }
        var worker = "legacy_worker_" + Guid.NewGuid().ToString("N");
        var password = Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(legacy.Database.AdminConnectionString))
        {
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin, $"CREATE ROLE {PostgresFixture.Quote(worker)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(legacy.Database.DatabaseName)} TO {PostgresFixture.Quote(worker)}");
        }
        await PostgresFixture.ExecuteAsync(legacy.Owner, $"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(worker)}; GRANT EXECUTE ON FUNCTION platform.claim_direct_action(uuid,text,integer),platform.permit_direct_action(uuid,uuid,uuid) TO {PostgresFixture.Quote(worker)}; GRANT SELECT ON integration.direct_action_outbox TO {PostgresFixture.Quote(worker)}");
        var lease = Guid.NewGuid();
        await using (var tx = await legacy.Owner.BeginTransactionAsync())
        {
            await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", legacy.Owner, tx)) { set.Parameters.AddWithValue(legacy.TenantId.ToString()); await set.ExecuteNonQueryAsync(); }
            await using (var seed = new NpgsqlCommand("INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2", legacy.Owner, tx)) { seed.Parameters.AddWithValue(legacy.TenantId); seed.Parameters.AddWithValue(worker); await seed.ExecuteNonQueryAsync(); }
            await using (var leased = new NpgsqlCommand("UPDATE integration.direct_action_outbox SET state='leased',lease_token=$3,lease_until=clock_timestamp()+interval '5 minutes' WHERE tenant_id=$1 AND id=$2", legacy.Owner, tx)) { leased.Parameters.AddWithValue(legacy.TenantId); leased.Parameters.AddWithValue(action); leased.Parameters.AddWithValue(lease); await leased.ExecuteNonQueryAsync(); }
            await tx.CommitAsync();
        }
        await legacy.Migrator.MigrateAsync("20261201089400_DirectActionScopeEnforce");
        var cs = new NpgsqlConnectionStringBuilder(legacy.Database.AdminConnectionString) { Username = worker, Password = password }.ConnectionString;
        await using (var login = new NpgsqlConnection(cs))
        {
            await login.OpenAsync();
            async Task Denied(string sql, params object[] values)
            {
                await using var tx = await login.BeginTransactionAsync();
                await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", login, tx)) { set.Parameters.AddWithValue(legacy.TenantId.ToString()); await set.ExecuteNonQueryAsync(); }
                await using var command = new NpgsqlCommand(sql, login, tx); foreach (var value in values) command.Parameters.AddWithValue(value);
                Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync())).SqlState);
            }
            await Denied("SELECT * FROM platform.claim_direct_action($1,'legacy',30)", legacy.TenantId);
            await Denied("SELECT * FROM platform.permit_direct_action($1,$2,$3)", legacy.TenantId, action, lease);
        }
        await using var check = await legacy.Owner.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", legacy.Owner, check)) { set.Parameters.AddWithValue(legacy.TenantId.ToString()); await set.ExecuteNonQueryAsync(); }
        await using var query = new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2", legacy.Owner, check);
        query.Parameters.AddWithValue(legacy.TenantId); query.Parameters.AddWithValue(action); Assert.Equal(1L, await query.ExecuteScalarAsync());
    }
}
