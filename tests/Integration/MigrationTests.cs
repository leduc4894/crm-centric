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
        Assert.Equal(0, (await MigratorProcess.RunAsync(database.MigrationConnectionString, database.ApplicationRole)).ExitCode);
        await using var connection = new NpgsqlConnection(database.MigrationConnectionString);
        await connection.OpenAsync();
        await PostgresFixture.ExecuteAsync(connection, "CREATE TABLE platform.sentinel(id int PRIMARY KEY); INSERT INTO platform.sentinel VALUES (42)");
        var options = new DbContextOptionsBuilder<PlatformDbContext>()
            .UseNpgsql(connection, provider => provider.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema))
            .Options;
        await using var context = new PlatformDbContext(options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await context.GetService<IMigrator>().MigrateAsync("0", timeout.Token);

        await AssertHistoryCountAsync(connection, 0);
        await AssertSentinelAsync(connection);
        Assert.Equal(0, (await MigratorProcess.RunAsync(database.MigrationConnectionString, database.ApplicationRole)).ExitCode);
        await AssertHistoryCountAsync(connection, 101);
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
            Assert.Equal(new[] { "__EFMigrationsHistory", "installation_activation_permits", "installation_approval_requests", "installation_approvals", "installation_bootstrap_permits", "installation_challenges", "installation_consent_requests", "installation_credential_deliveries", "installation_credential_intents", "installation_disable_intents", "installation_egress_consents", "installation_egress_policy_head", "installation_egress_policy_history", "installation_issuer_bindings", "installation_issuer_provision_intents", "installation_manifest_snapshots", "installation_schema_permits", "installation_schema_snapshots", "installation_trust_head", "installation_trust_history", "installation_uninstall_requests", "installation_work", "installations", "integration_authorization_checks", "integration_authorization_clock", "integration_receiver_client_owners", "integration_receiver_trust_head", "integration_receiver_trust_history", "invites", "manifest_candidates", "manifest_schemas", "memberships", "staff_bindings", "tenants" }, names);
        }
        await using var history = new NpgsqlCommand("SELECT \"MigrationId\" FROM platform.\"__EFMigrationsHistory\" ORDER BY \"MigrationId\"", connection);
        await using var rows = await history.ExecuteReaderAsync();
        var migrations = new List<string>();
        while (await rows.ReadAsync()) migrations.Add(rows.GetString(0));
        Assert.Equal(new[]
        {
            "20261108144703_InitialPlatformInfrastructure", "20261116000000_TenantFoundation",
            "20261118000000_TenantLifecycle", "20261118010000_VerifiedStaffBindings",
            "20261126000000_Invitations", "20261127000000_ContactFoundation",
            "20261127010000_ContactEmailUpsert", "20261127020000_ContactTagsFoundation",
            "20261127030000_CustomFields", "20261127031000_ContactTagAssignment",
            "20261127032000_ContactFieldValue", "20261127033000_AtomicContactAttributes",
            "20261127034000_DefinitionNames", "20261127035000_ExactFieldNumbers",
            "20261127036000_ExactNumberWhitespace", "20261127040000_TimelineEntries",
            "20261127041000_AtomicContactNote", "20261128000000_ManifestRegistry",
            "20261128010000_ManifestRegistryIsolation", "20261128020000_InstallationStorage",
            "20261128030000_InstallationAcceptance", "20261128040000_InstallationAcceptanceAudit", "20261128050000_InstallationWorkClaims", "20261128060000_InstallationWorkFailures", "20261128070000_InstallationWorkerDiscovery", "20261128080000_InstallationTrustHead", "20261128090000_InstallationManifestSnapshots", "20261128100000_InstallationSignedArtifacts", "20261128110000_InstallationManifestSummary", "20261128120000_InstallationEgressConsent", "20261128130000_InstallationConsentReverification", "20261128140000_InstallationBootstrapPermits", "20261128150000_InstallationEgressPolicyProfile", "20261128160000_InstallationEgressAlabelGuard", "20261128170000_InstallationBootstrapConsumption", "20261128180000_InstallationBootstrapDeadline", "20261128190000_InstallationEgressNetworks", "20261128200000_InstallationBootstrapPolicyBinding", "20261128210000_InstallationBootstrapCapability", "20261128220000_InstallationInternalFailure", "20261128230000_InstallationWorkSource", "20261128240000_InstallationSchemaCandidate", "20261128250000_InstallationConsentIdentity", "20261128260000_InstallationSchemaWorkClaims", "20261128270000_InstallationSchemaWorkHeartbeat", "20261128280000_InstallationSchemaWorkFailures", "20261128290000_InstallationSchemaPolicyLock", "20261128300000_InstallationSchemaPermits", "20261128310000_InstallationSchemaPermitConsumption", "20261128320000_InstallationSchemaSnapshots", "20261128330000_InstallationSchemaCorrelation", "20261128340000_InstallationSchemaSummary", "20261128350000_InstallationSchemaSummaryStates", "20261128360000_InstallationApprovalProof", "20261128370000_InstallationApprovals", "20261128380000_InstallationActivatingSummary", "20261128390000_InstallationApprovalIdentity", "20261128400000_InstallationActivationProof", "20261128410000_InstallationActivationApproval", "20261128420000_InstallationActivationClaims", "20261128430000_InstallationChallenges", "20261128440000_InstallationChallengeRead", "20261128450000_InstallationConsentRequests", "20261128460000_InstallationConsentProcessing", "20261128470000_InstallationApprovalRequests", "20261128480000_InstallationCredentialIntents", "20261128490000_InstallationCredentialIntentRead", "20261128500000_InstallationPendingUninstall", "20261128510000_InstallationVaultRetirement", "20261128520000_InstallationChallengeCredentialFence", "20261128530000_InstallationActivationPermits", "20261128540000_InstallationCredentialDelivery", "20261128550000_InstallationDeliveryFence", "20261128560000_InstallationApprovalExpiryFence", "20261128570000_InstallationHealthEvidence", "20261128580000_IntegrationAuthorizationReplay", "20261128590000_IntegrationAuthorizationNotBefore", "20261128600000_IntegrationReceiverTrust", "20261128610000_InstallationVaultRetirementResume", "20261128620000_IntegrationAuthorizationCertificateExpiry", "20261128630000_IntegrationReceiverClientOwnership", "20261128640000_InstallationActiveState", "20261128650000_InstallationActiveActionProof", "20261128660000_IntegrationGateTrustReader", "20261128670000_IntegrationGateLoggingGuard", "20261128680000_InstallationGrantedScopeSummary", "20261128690000_InstallationDisableIntent", "20261128700000_InstallationDisableRetryFence", "20261128710000_InstallationIssuerBindings", "20261128720000_InstallationDisableRevocationStages", "20261128730000_InstallationDisableVaultBinding", "20261128740000_InstallationDisableDiscovery", "20261128750000_InstallationRetiredUninstall", "20261128760000_InstallationUninstallRequests", "20261128770000_InstallationDisableSummary", "20261128780000_InstallationUninstallRequestAudit", "20261128790000_InstallationIssuerProvisionIntent", "20261128800000_InstallationIssuerSecretRetirement", "20261128810000_InstallationIssuerTrustReader", "20261128820000_InstallationIssuerPreparationQueue", "20261128830000_InstallationMultipleIssuerBindings"
        }, migrations);
    }
}
