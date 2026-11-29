using System.Data;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class InstallationSchemaTests : IAsyncLifetime
{
    private readonly PostgresFixture db = new(durableCommits: true);
    private readonly Guid tenant = Guid.NewGuid(), other = Guid.NewGuid();
    private NpgsqlConnection owner = null!;
    private PlatformDbContext context = null!;

    public async Task InitializeAsync()
    {
        await db.InitializeAsync();
        owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        await context.Database.MigrateAsync();
        foreach (var id in new[] { tenant, other })
            await Scalar(owner, "SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','correlation')", id);
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
    }

    public async Task DisposeAsync()
    {
        if (context is not null) await context.DisposeAsync();
        if (owner is not null) await owner.DisposeAsync();
        await db.DisposeAsync();
    }

    private static async Task<object?> Scalar(NpgsqlConnection connection, string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return await command.ExecuteScalarAsync();
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task Vault_retirement_resume_downgrade_requires_read_committed(IsolationLevel level)
    {
        await using var connection=new NpgsqlConnection(db.MigrationConnectionString);
        await connection.OpenAsync();
        await using var transaction=await connection.BeginTransactionAsync(level);
        var sql=context.GetService<IMigrator>().GenerateScript("20261128610000_InstallationVaultRetirementResume",
            "20261128600000_IntegrationReceiverTrust",MigrationsSqlGenerationOptions.NoTransactions);
        await using var command=new NpgsqlCommand(sql,connection,transaction);
        var error=await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Contains("read committed",error.MessageText,StringComparison.OrdinalIgnoreCase);
        await transaction.RollbackAsync();
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task Audit_downgrade_rejects_stale_snapshot_and_preserves_concurrent_acceptance(IsolationLevel level)
    {
        await using var snapshot = new NpgsqlConnection(db.MigrationConnectionString);
        await snapshot.OpenAsync();
        await using var tx = await snapshot.BeginTransactionAsync(level);
        await Scalar(snapshot, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        Assert.Equal(0L, await Scalar(snapshot, "SELECT count(*) FROM platform.installations"));
        await using (var writer = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await writer.OpenAsync();
            await Scalar(writer, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
            await Scalar(writer, "INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)", tenant, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        }
        var sql = context.GetService<IMigrator>().GenerateScript("20261128040000_InstallationAcceptanceAudit", "20261128030000_InstallationAcceptance", MigrationsSqlGenerationOptions.NoTransactions);
        await using var command = new NpgsqlCommand(sql, snapshot, tx);
        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Contains("read committed", error.MessageText, StringComparison.OrdinalIgnoreCase);
        await tx.RollbackAsync();
        await Scalar(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        Assert.Equal(1L, await Scalar(owner, "SELECT count(*) FROM platform.installations"));
        Assert.Equal(1L, await Scalar(owner, "SELECT count(*) FROM audit.entries WHERE action='installation.accepted'"));
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task Downgrade_rejects_stale_snapshot_before_lock_and_preserves_concurrent_insert(IsolationLevel level)
    {
        await using var snapshot = new NpgsqlConnection(db.MigrationConnectionString);
        await snapshot.OpenAsync();
        await using var transaction = await snapshot.BeginTransactionAsync(level);
        await Scalar(snapshot, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        Assert.Equal(0L, await Scalar(snapshot, "SELECT count(*) FROM platform.installations"));
        await using (var writer = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await writer.OpenAsync();
            await Scalar(writer, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
            await Scalar(writer, "INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)", tenant, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        }
        var sql = context.GetService<IMigrator>().GenerateScript("20261128020000_InstallationStorage",
            "20261128010000_ManifestRegistryIsolation", MigrationsSqlGenerationOptions.NoTransactions);
        await using var command = new NpgsqlCommand(sql, snapshot, transaction);
        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Contains("read committed", error.MessageText, StringComparison.OrdinalIgnoreCase);
        await transaction.RollbackAsync();
        await Scalar(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        Assert.Equal(1L, await Scalar(owner, "SELECT count(*) FROM platform.installations"));
    }

    [Fact]
    public async Task Readiness_rejects_disabled_installation_audit_trigger()
    {
        await Scalar(owner, "ALTER TABLE platform.installations DISABLE TRIGGER audit_installation_acceptance");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema: true));
    }

    [Fact]
    public async Task Readiness_rejects_acceptance_function_public_or_search_path_drift()
    {
        const string signature = "platform.accept_installation(uuid,text,text,uuid,text,uuid)";
        await Scalar(owner, $"GRANT EXECUTE ON FUNCTION {signature} TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema: true));
        await Scalar(owner, $"REVOKE EXECUTE ON FUNCTION {signature} FROM PUBLIC");
        await Scalar(owner, $"ALTER FUNCTION {signature} SET search_path=public");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema: true));
    }

    [Fact]
    public async Task Uninstall_migration_downgrade_preserves_recorded_audit()
    {
        await Scalar(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        await Scalar(owner,"INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id) VALUES($1,$2,'issuer','subject','installation.uninstalled',$3,'Uninstalled','correlation')",Guid.NewGuid(),tenant,Guid.NewGuid());
        var error=await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128490000_InstallationCredentialIntentRead"));
        Assert.Contains("forward fix",error.MessageText);
        Assert.Equal(1L,await Scalar(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.uninstalled'",tenant));
    }

    [Fact]
    public async Task Health_evidence_guard_rejects_application_and_public_execution()
    {
        const string signature="platform.guard_installation_health_evidence(uuid,uuid,uuid,bigint,text,text,uuid,uuid,bytea)";
        await Scalar(owner,$"GRANT EXECUTE ON FUNCTION {signature} TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await Scalar(owner,$"REVOKE EXECUTE ON FUNCTION {signature} FROM PUBLIC");
        await Scalar(owner,$"GRANT EXECUTE ON FUNCTION {signature} TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }

    [Fact]
    public async Task Credential_delivery_readiness_rejects_public_access_and_rls_drift()
    {
        await Scalar(owner,"ALTER TABLE platform.installation_credential_deliveries NO FORCE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await Scalar(owner,"ALTER TABLE platform.installation_credential_deliveries FORCE ROW LEVEL SECURITY");
        const string signature="platform.confirm_installation_credential_delivery(uuid,uuid,uuid,bigint,text,text,uuid,uuid,bigint,text,uuid)";
        await Scalar(owner,$"GRANT EXECUTE ON FUNCTION {signature} TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }

    [Fact]
    public async Task Activation_permit_readiness_requires_rls_and_private_functions()
    {
        await Scalar(owner,"ALTER TABLE platform.installation_activation_permits NO FORCE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await Scalar(owner,"ALTER TABLE platform.installation_activation_permits FORCE ROW LEVEL SECURITY");
        const string signature="platform.consume_installation_activation_permit(uuid,uuid,uuid,uuid,bigint,text,text,text,bytea,uuid,bytea)";
        await Scalar(owner,$"GRANT EXECUTE ON FUNCTION {signature} TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }

    [Fact]
    public async Task Vault_retirement_functions_reject_application_or_public_execution()
    {
        const string signature="platform.begin_installation_vault_retirement(uuid,uuid,uuid,text,text)";
        await Scalar(owner,$"GRANT EXECUTE ON FUNCTION {signature} TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await Scalar(owner,$"REVOKE EXECUTE ON FUNCTION {signature} FROM PUBLIC");
        await Scalar(owner,$"GRANT EXECUTE ON FUNCTION {signature} TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }

    [Fact]
    public async Task Uninstall_function_rejects_public_and_delegable_execution()
    {
        const string signature="platform.uninstall_pending_installation(uuid,uuid,text,text,bigint,uuid)";
        await Scalar(owner,$"GRANT EXECUTE ON FUNCTION {signature} TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await Scalar(owner,$"REVOKE EXECUTE ON FUNCTION {signature} FROM PUBLIC");
        await Scalar(owner,$"GRANT EXECUTE ON FUNCTION {signature} TO {PostgresFixture.Quote(db.ApplicationRole)} WITH GRANT OPTION");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }

    [Fact]
    public async Task Readiness_rejects_work_access_through_set_role()
    {
        var elevated = "installation_extra_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync();
        await Scalar(admin, $"CREATE ROLE {PostgresFixture.Quote(elevated)} NOLOGIN");
        await Scalar(owner, $"GRANT SELECT ON platform.installation_work TO {PostgresFixture.Quote(elevated)}");
        await Scalar(admin, $"GRANT {PostgresFixture.Quote(elevated)} TO {PostgresFixture.Quote(db.ApplicationRole)} WITH INHERIT FALSE, SET TRUE");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema: true));
    }

    [Fact]
    public async Task Acceptance_downgrade_empty_succeeds_and_populated_is_rejected()
    {
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261128020000_InstallationStorage");
        Assert.Equal(DBNull.Value, await Scalar(owner, "SELECT to_regprocedure('platform.accept_installation(uuid,text,text,uuid,text,uuid)')::text"));
        await migrator.MigrateAsync();
        await Scalar(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        await Scalar(owner, "INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)", tenant, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync("20261128020000_InstallationStorage"));
        Assert.Equal(1L, await Scalar(owner, "SELECT count(*) FROM platform.installations"));
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task Acceptance_downgrade_rejects_stale_snapshot_and_preserves_concurrent_insert(IsolationLevel level)
    {
        await using var snapshot = new NpgsqlConnection(db.MigrationConnectionString);
        await snapshot.OpenAsync();
        await using var tx = await snapshot.BeginTransactionAsync(level);
        await Scalar(snapshot, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        Assert.Equal(0L, await Scalar(snapshot, "SELECT count(*) FROM platform.installations"));
        await using (var writer = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await writer.OpenAsync();
            await Scalar(writer, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
            await Scalar(writer, "INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)", tenant, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        }
        var sql = context.GetService<IMigrator>().GenerateScript("20261128030000_InstallationAcceptance", "20261128020000_InstallationStorage", MigrationsSqlGenerationOptions.NoTransactions);
        await using var command = new NpgsqlCommand(sql, snapshot, tx);
        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Contains("read committed", error.MessageText, StringComparison.OrdinalIgnoreCase);
        await tx.RollbackAsync();
        await Scalar(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        Assert.Equal(1L, await Scalar(owner, "SELECT count(*) FROM platform.installations"));
    }

    [Fact]
    public async Task App_cannot_mutate_store_and_work_cannot_cross_tenants()
    {
        var installation = Guid.NewGuid();
        await Scalar(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        await Scalar(owner, "INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)", tenant, installation, Guid.NewGuid(), Guid.NewGuid());
        await Scalar(owner, "SELECT set_config('crm.tenant_id',$1,false)", other.ToString());
        var crossTenant = await Assert.ThrowsAsync<PostgresException>(() => Scalar(owner,
            "INSERT INTO platform.installation_work(tenant_id,id,installation_id) VALUES($1,$2,$3)", other, Guid.NewGuid(), installation));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, crossTenant.SqlState);
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString);
        await app.OpenAsync();
        await Scalar(app, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        var readWork = await Assert.ThrowsAsync<PostgresException>(() => Scalar(app, "SELECT count(*) FROM platform.installation_work"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, readWork.SqlState);
        var writeInstallation = await Assert.ThrowsAsync<PostgresException>(() => Scalar(app,
            "DELETE FROM platform.installations WHERE tenant_id=$1 AND id=$2", tenant, installation));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, writeInstallation.SqlState);
    }

    [Fact]
    public async Task Readiness_rejects_column_level_work_read_grants()
    {
        await Scalar(owner, $"GRANT SELECT(id) ON platform.installation_work TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema: true));
    }

    [Fact]
    public async Task Readiness_rejects_missing_forced_rls_and_downgrade_preserves_work()
    {
        await Scalar(owner, "ALTER TABLE platform.installation_work NO FORCE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema: true));
        await Scalar(owner, "ALTER TABLE platform.installation_work FORCE ROW LEVEL SECURITY");
        await DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema: true);
        await Scalar(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        await Scalar(owner, "INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)", tenant, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var error = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128010000_ManifestRegistryIsolation"));
        Assert.Contains("forward fix", error.MessageText);
    }

    [Fact]
    public async Task Installation_and_work_are_tenant_scoped_and_force_rls()
    {
        foreach (var name in new[] { "platform.installations", "platform.installation_work" })
        {
            Assert.NotEqual(DBNull.Value, await Scalar(owner, "SELECT to_regclass($1)::text", name));
            Assert.Equal(true, await Scalar(owner, "SELECT relrowsecurity AND relforcerowsecurity FROM pg_class WHERE oid=to_regclass($1)", name));
        }
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString);
        await app.OpenAsync();
        Assert.Equal(false, await Scalar(app, "SELECT rolsuper OR rolbypassrls FROM pg_roles WHERE rolname=current_user"));
        foreach (var id in new[] { tenant, other })
        {
            await Scalar(owner, "SELECT set_config('crm.tenant_id',$1,false)", id.ToString());
            await Scalar(owner, "INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)", id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        }
        foreach (var id in new[] { tenant, other })
        {
            await Scalar(app, "SELECT set_config('crm.tenant_id',$1,false)", id.ToString());
            Assert.Equal(1L, await Scalar(app, "SELECT count(*) FROM platform.installations"));
        }
        await Scalar(app, "SELECT set_config('crm.tenant_id','',false)");
        Assert.Equal(0L, await Scalar(app, "SELECT count(*) FROM platform.installations"));
    }
}
