using System.Text.Json;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class MigrationTests : IAsyncLifetime
{
    private readonly PostgresFixture database = new();
    public Task InitializeAsync() => database.InitializeAsync();
    public Task DisposeAsync() => database.DisposeAsync();

    [Fact]
    public async Task Latest_role_grants_preserve_historical_wrapper_fences()
    {
        await using var owner = new NpgsqlConnection(database.MigrationConnectionString);
        await owner.OpenAsync();
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        await context.Database.MigrateAsync();
        await DatabaseRoleGrants.ApplyAsync(owner, database.ApplicationRole, default);
        await using var check = new NpgsqlCommand("""
            SELECT has_function_privilege($1,'platform.request_installation_reapproval(uuid,uuid,bigint,text,text,text)','EXECUTE'),
                   has_function_privilege($1,'platform.reapproval_evidence(uuid,uuid,bigint,text,text)','EXECUTE'),
                   has_function_privilege($1,'platform.stage_manifest_release(uuid,uuid,bytea,jsonb,text,text,uuid)','EXECUTE'),
                   has_function_privilege($1,'platform.stage_verified_release(uuid,uuid,bytea,jsonb,text,text,bytea,text,bytea,text,text,uuid)','EXECUTE')
            """, owner);
        check.Parameters.AddWithValue(database.ApplicationRole);
        await using var reader = await check.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.False(reader.GetBoolean(0));
        Assert.False(reader.GetBoolean(1));
        Assert.False(reader.GetBoolean(2));
        Assert.True(reader.GetBoolean(3));
    }

    [Fact]
    public async Task Reapproval_upgrade_removes_legacy_grants_and_rollback_keeps_the_verifier_fence()
    {
        const string previous = "20261201041000_InstallationReapproval";
        const string target = "20261201042000_IsolatedReapproval";
        const string request = "platform.request_installation_reapproval(uuid,uuid,bigint,text,text,text)";
        const string evidence = "platform.reapproval_evidence(uuid,uuid,bigint,text,text)";
        await using var owner = new NpgsqlConnection(database.MigrationConnectionString);
        await owner.OpenAsync();
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync(previous);
        var appRole = PostgresFixture.Quote(database.ApplicationRole);
        await PostgresFixture.ExecuteAsync(owner, $"GRANT USAGE ON SCHEMA platform TO {appRole}; GRANT EXECUTE ON FUNCTION {request},{evidence} TO {appRole}");
        // The deployed migrator validates existing privileges before applying the next migration.
        await DatabaseRoleGrants.ValidateAsync(owner, database.ApplicationRole, default);
        await migrator.MigrateAsync(target);
        await using var app = new NpgsqlConnection(database.ApplicationConnectionString);
        await app.OpenAsync();
        await using var acl = new NpgsqlCommand("SELECT has_function_privilege(current_user,$1,'EXECUTE') OR has_function_privilege(current_user,$2,'EXECUTE')", app);
        acl.Parameters.AddWithValue(request);
        acl.Parameters.AddWithValue(evidence);
        Assert.Equal(false, await acl.ExecuteScalarAsync());
        await migrator.MigrateAsync(previous);
        Assert.Equal(false, await acl.ExecuteScalarAsync());
        // A downgraded bootstrap can regrant the old signature. The authenticated login still has no verifier authority.
        await PostgresFixture.ExecuteAsync(owner, $"GRANT EXECUTE ON FUNCTION {request} TO {appRole}");
        await using var retry = new NpgsqlCommand("SELECT platform.request_installation_reapproval(gen_random_uuid(),gen_random_uuid(),1,'issuer','owner','test')", app);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => retry.ExecuteScalarAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        Assert.Equal("REAPPROVAL_AUTHORITY_DENIED", denied.MessageText);
        await migrator.MigrateAsync(target);
        Assert.Equal(false, await acl.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("integration", "INSERT,UPDATE", "TABLES")]
    [InlineData("platform", "EXECUTE", "FUNCTIONS")]
    public async Task Operator_scope_migration_rejects_named_default_acl_atomically(string schema, string privileges, string objects)
    {
        await using var owner = new NpgsqlConnection(database.MigrationConnectionString);
        await owner.OpenAsync();
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201038000_ProvedInboundLineage");
        const string grantee = "unrelated_workload";
        await using var admin = new NpgsqlConnection(database.AdminConnectionString);
        await admin.OpenAsync();
        await PostgresFixture.ExecuteAsync(admin, $"CREATE ROLE {grantee}");
        await PostgresFixture.ExecuteAsync(owner, $"ALTER DEFAULT PRIVILEGES IN SCHEMA {schema} GRANT {privileges} ON {objects} TO {grantee}");
        var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync());
        Assert.Equal("PROVISION_SCOPE_ACL_INVALID", error.MessageText);
        await using var check = new NpgsqlCommand("SELECT to_regclass('integration.operator_provision_scopes') IS NULL", owner);
        Assert.Equal(true, await check.ExecuteScalarAsync());
        await PostgresFixture.ExecuteAsync(owner, $"ALTER DEFAULT PRIVILEGES IN SCHEMA {schema} REVOKE {privileges} ON {objects} FROM {grantee}");
        await migrator.MigrateAsync();
    }

    [Fact]
    public async Task Operator_scope_forward_upgrade_rejects_column_grants_atomically()
    {
        const string target = "20261201040000_OperatorProvisionAuthority";
        await using var owner = new NpgsqlConnection(database.MigrationConnectionString);
        await owner.OpenAsync();
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201039000_OperatorProvisionIntent");
        const string grantee = "unrelated_workload";
        await using var admin = new NpgsqlConnection(database.AdminConnectionString);
        await admin.OpenAsync();
        await PostgresFixture.ExecuteAsync(admin, $"CREATE ROLE {grantee}");
        await PostgresFixture.ExecuteAsync(admin, """CREATE ROLE "Provision Review" LOGIN""");
        await PostgresFixture.ExecuteAsync(owner, """
            SELECT set_config('crm.tenant_id', gen_random_uuid()::text, false);
            INSERT INTO integration.operator_provision_scopes(login_oid,login_name,tenant_id,installation_id,operation_id,issuer,subject)
            SELECT oid,rolname,current_setting('crm.tenant_id')::uuid,gen_random_uuid(),gen_random_uuid(),'issuer','subject'
                FROM pg_catalog.pg_roles WHERE rolname='Provision Review';
            GRANT EXECUTE ON FUNCTION platform.operator_provision_intent(uuid,uuid,uuid,bytea,uuid) TO "Provision Review";
            """);
        await PostgresFixture.ExecuteAsync(owner, $"GRANT UPDATE(subject) ON integration.operator_provision_scopes TO {grantee}");
        var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(target));
        Assert.Equal("PROVISION_SCOPE_ACL_INVALID", error.MessageText);
        await using (var rollback = new NpgsqlCommand("""
            SELECT relforcerowsecurity AND NOT EXISTS(SELECT FROM platform."__EFMigrationsHistory"
                WHERE "MigrationId"='20261201040000_OperatorProvisionAuthority')
            FROM pg_catalog.pg_class WHERE oid='integration.operator_provision_scopes'::regclass
            """, owner))
            Assert.Equal(true, await rollback.ExecuteScalarAsync());
        await PostgresFixture.ExecuteAsync(owner, $"REVOKE UPDATE(subject) ON integration.operator_provision_scopes FROM {grantee}");
        await migrator.MigrateAsync(target);
        await using var check = new NpgsqlCommand("""
            SELECT prosrc LIKE '%FROM pg_catalog.pg_roles%' AND prosrc NOT LIKE '%session_user::regrole%'
                AND prosrc NOT SIMILAR TO '%FROM pg_(roles|auth_members|namespace|proc|class) %'
            FROM pg_catalog.pg_proc WHERE oid='platform.operator_provision_intent(uuid,uuid,uuid,bytea,uuid)'::regprocedure
            """, owner);
        Assert.Equal(true, await check.ExecuteScalarAsync());
        await using var preserved = new NpgsqlCommand("""
            SELECT has_function_privilege('Provision Review','platform.operator_provision_intent(uuid,uuid,uuid,bytea,uuid)','EXECUTE')
                AND EXISTS(SELECT FROM integration.operator_provision_scopes WHERE login_name='Provision Review')
            """, owner);
        Assert.Equal(true, await preserved.ExecuteScalarAsync());
        await migrator.MigrateAsync("20261201039000_OperatorProvisionIntent");
        await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync("20261201038000_ProvedInboundLineage"));
        Assert.Equal(true, await preserved.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_provenance_rollback_restores_only_previous_staging_grants(bool historicalWithoutInventory)
    {
        const string previous = "20261201015000_StageManifestRelease";
        const string target = "20261201016000_ManifestProvenance";
        const string legacy = "platform.stage_manifest_release(uuid,uuid,bytea,jsonb,text,text,uuid)";
        const string wrapper = "platform.stage_verified_release(uuid,uuid,bytea,jsonb,text,text,bytea,text,bytea,text,text,uuid)";
        await using var owner = new NpgsqlConnection(database.MigrationConnectionString);
        await owner.OpenAsync();
        await using var admin = new NpgsqlConnection(database.AdminConnectionString);
        await admin.OpenAsync();
        string later = "later_" + Guid.NewGuid().ToString("N"), revoked = "revoked_" + Guid.NewGuid().ToString("N");
        await PostgresFixture.ExecuteAsync(admin, $"CREATE ROLE {later}; CREATE ROLE {revoked}");
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync(previous);
        await PostgresFixture.ExecuteAsync(owner, $"GRANT EXECUTE ON FUNCTION {legacy} TO {PostgresFixture.Quote(database.ApplicationRole)}, {revoked}");
        async Task<bool> HasGrant(string role, string function)
        {
            await using var cmd = new NpgsqlCommand("SELECT has_function_privilege($1,$2,'EXECUTE')", owner);
            cmd.Parameters.Add(new NpgsqlParameter { Value=role });
            cmd.Parameters.Add(new NpgsqlParameter { Value=function });
            return (bool)(await cmd.ExecuteScalarAsync())!;
        }
        await migrator.MigrateAsync(target);
        Assert.False(await HasGrant(database.ApplicationRole, legacy));
        Assert.True(await HasGrant(revoked, wrapper));
        await PostgresFixture.ExecuteAsync(owner, $"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(database.ApplicationRole)}; GRANT EXECUTE ON FUNCTION {wrapper} TO {PostgresFixture.Quote(database.ApplicationRole)}");
        await PostgresFixture.ExecuteAsync(owner, $"GRANT EXECUTE ON FUNCTION {wrapper} TO {later}; REVOKE EXECUTE ON FUNCTION {wrapper} FROM {revoked}");
        if (historicalWithoutInventory)
            await PostgresFixture.ExecuteAsync(owner, "DROP TABLE integration.staging_rollback_roles");
        await migrator.MigrateAsync(previous);
        if (historicalWithoutInventory)
        {
            Assert.False(await HasGrant(database.ApplicationRole, legacy));
            // Recovery runbook uses the single role independently verified against prior release configuration.
            await PostgresFixture.ExecuteAsync(owner, $"GRANT EXECUTE ON FUNCTION {legacy} TO {PostgresFixture.Quote(database.ApplicationRole)}");
        }
        Assert.True(await HasGrant(database.ApplicationRole, legacy));
        Assert.False(await HasGrant(later, legacy));
        Assert.False(await HasGrant(revoked, legacy));
        Assert.False(await HasGrant("public", legacy));
        await using var runtime = new NpgsqlConnection(database.ApplicationConnectionString);
        await runtime.OpenAsync();
        await using var stage = new NpgsqlCommand("""
            SELECT platform.stage_manifest_release(gen_random_uuid(),gen_random_uuid(),'{}'::bytea,'[]'::jsonb,
                'issuer','unbound',gen_random_uuid())
            """, runtime);
        Assert.Equal("INSTALLATION_FORBIDDEN", await stage.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Up_creates_platform_schema_and_history()
    {
        Assert.Equal(0, (await MigratorProcess.RunAsync(database.MigrationConnectionString, database.ApplicationRole)).ExitCode);
        await AssertHistoryAsync();
    }

    [Fact]
    public async Task Up_twice_is_idempotent()
    {
        Assert.Equal(0, (await MigratorProcess.RunAsync(database.MigrationConnectionString, database.ApplicationRole)).ExitCode);
        Assert.Equal(0, (await MigratorProcess.RunAsync(database.MigrationConnectionString, database.ApplicationRole)).ExitCode);
        await AssertHistoryAsync();
    }

    [Fact]
    public async Task Down_then_up_preserves_unowned_objects()
    {
        await using var connection = new NpgsqlConnection(database.MigrationConnectionString);
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseNpgsql(connection, provider => provider.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema))
            .Options;
        await using var context = new PlatformDbContext(options);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261108144703_InitialPlatformInfrastructure");
        await PostgresFixture.ExecuteAsync(connection, "CREATE TABLE platform.sentinel(id int PRIMARY KEY); INSERT INTO platform.sentinel VALUES (42)");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await migrator.MigrateAsync("0", timeout.Token);

        await AssertHistoryCountAsync(connection, 0);
        await AssertSentinelAsync(connection);
        Assert.Equal(0, (await MigratorProcess.RunAsync(database.MigrationConnectionString, database.ApplicationRole)).ExitCode);
        await AssertHistoryMatchesAssemblyAsync(connection);
        var blocked = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync("0"));
        Assert.Equal("DIRECT_ACTION_LIST_ROLLBACK_UNSAFE", blocked.MessageText);
        await AssertHistoryMatchesAssemblyAsync(connection);
        await AssertSentinelAsync(connection);
    }

    [Fact]
    public async Task Ddl_failure_never_reports_success()
    {
        await using var admin = new NpgsqlConnection(database.AdminConnectionString);
        await admin.OpenAsync();
        await using var migrationConnection = new NpgsqlConnection(database.MigrationConnectionString);
        await migrationConnection.OpenAsync();
        await using (var boundary = new NpgsqlCommand("""
            SELECT NOT rolsuper AND NOT rolbypassrls
              AND NOT EXISTS (SELECT FROM pg_database WHERE datname=current_database() AND datdba=r.oid)
              AND has_database_privilege(current_user, current_database(), 'CREATE')
            FROM pg_roles r WHERE rolname=current_user
            """, migrationConnection))
        {
            Assert.Equal(true, await boundary.ExecuteScalarAsync());
        }
        await PostgresFixture.ExecuteAsync(admin, $"REVOKE CREATE ON DATABASE {PostgresFixture.Quote(database.DatabaseName)} FROM {PostgresFixture.Quote(database.MigrationRole)}");

        AssertMigrationFailure(await MigratorProcess.RunAsync(database.MigrationConnectionString, database.ApplicationRole));
        // Failure occurs before EF can create its history table or commit an initial row.
        await using (var history = new NpgsqlCommand("SELECT to_regclass('platform.\"__EFMigrationsHistory\"') IS NULL", admin))
            Assert.Equal(true, await history.ExecuteScalarAsync());

        await PostgresFixture.ExecuteAsync(admin, $"GRANT CREATE ON DATABASE {PostgresFixture.Quote(database.DatabaseName)} TO {PostgresFixture.Quote(database.MigrationRole)}");
        Assert.Equal(0, (await MigratorProcess.RunAsync(database.MigrationConnectionString, database.ApplicationRole)).ExitCode);
        Assert.Equal(0, (await MigratorProcess.RunAsync(database.MigrationConnectionString, database.ApplicationRole)).ExitCode);
        await AssertHistoryAsync();
    }

    [Fact]
    public async Task Missing_application_role_fails_safely()
    {
        AssertMigrationFailure(await MigratorProcess.RunAsync(database.MigrationConnectionString, "missing_" + Guid.NewGuid().ToString("N")));
        await using var admin = new NpgsqlConnection(database.AdminConnectionString);
        await admin.OpenAsync();
        // Role preflight fails before migration, so this failure leaves no partial provisioning.
        await using (var history = new NpgsqlCommand("SELECT to_regclass('platform.\"__EFMigrationsHistory\"') IS NULL", admin))
            Assert.Equal(true, await history.ExecuteScalarAsync());

        Assert.Equal(0, (await MigratorProcess.RunAsync(database.MigrationConnectionString, database.ApplicationRole)).ExitCode);
        Assert.Equal(0, (await MigratorProcess.RunAsync(database.MigrationConnectionString, database.ApplicationRole)).ExitCode);
        await AssertHistoryAsync();
    }

    private static void AssertMigrationFailure(MigratorProcess.Result result)
    {
        Assert.Equal(1, result.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(result.StandardOutput));
        using var error = JsonDocument.Parse(result.StandardError);
        Assert.Equal("DATABASE_MIGRATION_FAILED", error.RootElement.GetProperty("reasonToken").GetString());
        Assert.True(Guid.TryParseExact(error.RootElement.GetProperty("correlationId").GetString(), "N", out var correlationId));
        Assert.NotEqual(Guid.Empty, correlationId);
    }

    private static async Task AssertHistoryCountAsync(NpgsqlConnection connection, long expected)
    {
        await using var history = new NpgsqlCommand("SELECT count(*) FROM platform.\"__EFMigrationsHistory\"", connection);
        Assert.Equal(expected, await history.ExecuteScalarAsync());
    }

    private static async Task AssertHistoryMatchesAssemblyAsync(NpgsqlConnection connection)
    {
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(connection,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        var expected = context.Database.GetMigrations().Order(StringComparer.Ordinal).ToArray();
        Assert.NotEmpty(expected);
        var actual = (await context.Database.GetAppliedMigrationsAsync()).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, actual);
    }

    private static async Task AssertSentinelAsync(NpgsqlConnection connection)
    {
        await using var sentinel = new NpgsqlCommand("SELECT id FROM platform.sentinel", connection);
        Assert.Equal(42, await sentinel.ExecuteScalarAsync());
    }

    private async Task AssertHistoryAsync()
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using (var schemas = new NpgsqlCommand("SELECT nspname FROM pg_namespace WHERE nspname NOT LIKE 'pg_%' AND nspname <> 'information_schema' ORDER BY nspname", connection))
        await using (var reader = await schemas.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal("audit", reader.GetString(0));
            Assert.True(await reader.ReadAsync());
            Assert.Equal("crm", reader.GetString(0));
            Assert.True(await reader.ReadAsync());
            Assert.Equal("integration", reader.GetString(0));
            Assert.True(await reader.ReadAsync());
            Assert.Equal("outbox", reader.GetString(0));
            Assert.True(await reader.ReadAsync());
            Assert.Equal("platform", reader.GetString(0));
            Assert.True(await reader.ReadAsync());
            Assert.Equal("public", reader.GetString(0));
            Assert.False(await reader.ReadAsync());
        }
        await using var tables = new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='platform' ORDER BY tablename", connection);
        await using (var reader = await tables.ExecuteReaderAsync())
        {
            var names = new List<string>();
            while (await reader.ReadAsync()) names.Add(reader.GetString(0));
            Assert.Equal(new[] { "__EFMigrationsHistory", "invites", "memberships", "staff_bindings", "tenants" }, names);
        }
        await using var history = new NpgsqlCommand("SELECT \"MigrationId\" FROM platform.\"__EFMigrationsHistory\" ORDER BY \"MigrationId\"", connection);
        await using var rows = await history.ExecuteReaderAsync();
        var migrations = new List<string>();
        while (await rows.ReadAsync()) migrations.Add(rows.GetString(0));
        var baseline = new[]
        {
            "20261108144703_InitialPlatformInfrastructure", "20261116000000_TenantFoundation",
            "20261118000000_TenantLifecycle", "20261118010000_VerifiedStaffBindings",
            "20261126000000_Invitations", "20261127000000_ContactFoundation",
            "20261127010000_ContactEmailUpsert", "20261127020000_ContactTagsFoundation",
            "20261127030000_CustomFields", "20261127031000_ContactTagAssignment",
            "20261127032000_ContactFieldValue", "20261127033000_AtomicContactAttributes",
            "20261127034000_DefinitionNames", "20261127035000_ExactFieldNumbers",
            "20261127036000_ExactNumberWhitespace", "20261127040000_TimelineEntries",
            "20261127041000_AtomicContactNote",
            "20261201010000_IntegrationBindings",
            "20261201011000_SecretOperations", "20261201012000_CredentialLifecycle",
            "20261201013000_CredentialEligibility", "20261201014000_ManifestSnapshots",
            "20261201015000_StageManifestRelease", "20261201016000_ManifestProvenance", "20261201017000_ReviewGuards",
            "20261201018000_PublisherAnchors", "20261201019000_PublisherLiteralOrigin", "20261201020000_InstallationRequests", "20261201021000_InstallationReceiptLifecycle", "20261201022000_DiscoveryCompletion", "20261201023000_InstallationProofFence", "20261201024000_InstallationClassification", "20261201025000_DiscoveryLease", "20261201026000_DiscoveryPublication", "20261201027000_PendingProofKey", "20261201028000_ProofKeyEligibility", "20261201029000_TrustBoundApproval", "20261201030000_ApprovalPrecondition",
            "20261201031000_PublisherRevocationReconciliation", "20261201032000_LiveInstallationAuthority",
            "20261201033000_ProvisioningRevocationFence", "20261201034000_InitialChallengeDelivery", "20261201035000_InstallationDisable", "20261201036000_ReceiptRotation", "20261201037000_RotationChallenge", "20261201038000_ProvedInboundLineage", "20261201039000_OperatorProvisionIntent", "20261201040000_OperatorProvisionAuthority", "20261201041000_InstallationReapproval", "20261201042000_IsolatedReapproval",
            "20261201043000_OutboundAuthority", "20261201044000_OutboundOperatorEnrollment", "20261201045000_OutboundProofCutover", "20261201046000_OutboundIssuerRetirement",
            "20261201049000_DirectConnections", "20261201050000_DirectConnectionMemberReads",
            "20261201051000_DirectCredentialLedger", "20261201052000_DirectCredentialLedgerHardening",
            "20261201053000_DirectCredentialGrantAuthority", "20261201054000_DirectCredentialPublication",
            "20261201055000_DirectCredentialRetirement", "20261201056000_DirectCredentialRevocation",
            "20261201057000_DirectWorkerTenantSource", "20261201058000_DirectCredentialPollDetails",
            "20261201059000_DirectCredentialTestRead", "20261201060000_DirectCredentialTestLimit",
            "20261201061000_DirectProbeRevocationFence", "20261201062000_DirectConnectionList",
            "20261201063000_DirectEventCatalog", "20261201064000_DirectEventCatalogAccess",
            "20261201065000_DirectConnectionLifecycle", "20261201066000_DirectActionCatalog",
            "20261201067000_DirectInboundBindingLookup", "20261201068000_DirectInboxDedupAuthority",
            "20261201069000_DirectInboxStorage", "20261201070000_DirectInboxAuthorityFence",
            "20261201071000_DirectInboxSnapshot", "20261201072000_DirectSubscriptionRevisionFence",
            "20261201073000_DirectInboxProbe", "20261201074000_DirectInboxIngressBoundary",
            "20261201075000_DirectEventDispatchLeases", "20261201076000_DirectEventRetention",
            "20261201078000_DirectEventLeasePayload", "20261201079000_DirectEventDispatchBoundary",
            "20261201080000_DirectInboxPayloadRotation",
            "20261201081000_DirectInboxIsolationFence",
            "20261201082000_DirectConnectionRetirement", "20261201083000_OutboundLifecycleRetirement", "20261201084000_OutboundObservedExpiry",
            "20261201085000_DirectTimelineProjection", "20261201086000_DirectProjectionReview",
            "20261201086100_DirectProjectionRotationAuthority",
            "20261201086200_DirectEventReviewList",
            "20261201086300_DirectEventAttachment",
            "20261201086400_TimelineChronology", "20261201086500_DirectProjectionFairClaim"
        };
        Assert.Equal(baseline, migrations.Take(baseline.Length));
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(connection,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        var expected = context.Database.GetMigrations().Order(StringComparer.Ordinal).ToArray();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, migrations.Order(StringComparer.Ordinal));
    }
}
