using System.Text.Json;
using System.Diagnostics;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Testcontainers.PostgreSql;
using Xunit;

namespace Integration;

public sealed class LocalBootstrapTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer database = CreateDatabase();
    private static PostgreSqlContainer CreateDatabase()
    {
        var builder = new PostgreSqlBuilder(ContainerImages.Pins["POSTGRES_IMAGE"])
            .WithPassword(Guid.NewGuid().ToString("N")).WithCommand("-c", "log_statement=none", "-c", "log_min_error_statement=panic");
        if (Environment.GetEnvironmentVariable("CI_RESOURCE_OWNER") is { } owner)
            builder = builder.WithLabel("io.crm-centric.ci-owner", owner);
        return builder.Build();
    }
    private readonly LocalSecretFixture secrets = new();
    private readonly string project = "test-" + Guid.NewGuid().ToString("N");
    public async Task InitializeAsync()
    {
        await database.StartAsync();
        await ContainerImages.CaptureImageEvidence(database.Id, new NpgsqlConnectionStringBuilder(database.GetConnectionString()).Password!);
    }
    public async Task DisposeAsync() { secrets.Dispose(); await database.DisposeAsync(); }
    private string Connection(string? role = null) => new NpgsqlConnectionStringBuilder(database.GetConnectionString())
    { Database = "crm", Username = role ?? "postgres", Password = role is null ? new NpgsqlConnectionStringBuilder(database.GetConnectionString()).Password : File.ReadAllText(role == "crm_app" ? secrets.ApplicationFile : secrets.MigratorFile), Pooling = false }.ConnectionString;
    private Task<MigratorProcess.Result> Bootstrap(string? workloads = null, bool provision = false) => MigratorProcess.RunAsync(null, null, arguments: [provision ? "--local-workload-bootstrap" : "--local-bootstrap"], environment: new Dictionary<string, string?>
    {
        ["LocalBootstrap__WorkloadSecretDirectory"] = workloads, ["LocalBootstrap__AdminConnectionString"] = database.GetConnectionString(), ["LocalBootstrap__DatabaseName"] = "crm", ["LocalBootstrap__ProjectId"] = project,
        ["LocalBootstrap__MigratorSecretFile"] = secrets.MigratorFile, ["LocalBootstrap__ApplicationSecretFile"] = secrets.ApplicationFile
    });
    private async Task Sql(string sql, bool maintenance = false)
    {
        await using var c = new NpgsqlConnection(maintenance ? database.GetConnectionString() : Connection());
        await c.OpenAsync(); await PostgresFixture.ExecuteAsync(c, sql);
    }
    private async Task<bool> Check(string sql, string? role = null)
    {
        await using var c = new NpgsqlConnection(Connection(role)); await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql,c); return await cmd.ExecuteScalarAsync() is true;
    }
    private async Task AssertMigrationHistory(string? role = null)
    {
        await using var connection = new NpgsqlConnection(Connection(role));
        await connection.OpenAsync();
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(connection,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        var expected = context.Database.GetMigrations().Order(StringComparer.Ordinal).ToArray();
        Assert.True(expected.Length >= 50);
        Assert.Contains("20261108144703_InitialPlatformInfrastructure", expected);
        var actual = (await context.Database.GetAppliedMigrationsAsync()).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, actual);
    }
    private void AssertSafe(MigratorProcess.Result result, bool success)
    {
        var output = result.StandardOutput + result.StandardError;
        foreach (var value in new[] { File.ReadAllText(secrets.MigratorFile), File.ReadAllText(secrets.ApplicationFile), new NpgsqlConnectionStringBuilder(database.GetConnectionString()).Password! })
            Assert.False(output.Contains(value, StringComparison.Ordinal), "Credential appeared in diagnostics.");
        foreach (var file in Directory.GetFiles(secrets.DirectoryPath, "crm_*_password"))
            Assert.False(output.Contains(File.ReadAllText(file), StringComparison.Ordinal), "Workload credential appeared in diagnostics.");
        Assert.Equal(success ? 0 : 1, result.ExitCode);
        using var json = JsonDocument.Parse(output);
        Assert.Equal("crm-bootstrap", json.RootElement.GetProperty("service").GetString());
        Assert.False(string.IsNullOrEmpty(json.RootElement.GetProperty("correlationId").GetString()));
        if (!success) Assert.Equal("LOCAL_SECRET_STATE_MISMATCH", json.RootElement.GetProperty("reasonToken").GetString());
    }
    [Fact]
    public async Task Adapter_bootstrap_reads_only_mounted_files_and_runs_real_cli()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "CrmPlatform.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var adminFile = Path.Combine(secrets.DirectoryPath, "admin");
        File.WriteAllText(adminFile, database.GetConnectionString());
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        File.SetUnixFileMode(adminFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var start = new ProcessStartInfo("bash") { WorkingDirectory = Path.Combine(root.FullName, "src/Platform.Migrator/bin/Release/net10.0"), RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(Path.Combine(root.FullName, "infra/compose/entrypoints/platform.sh"));
        start.ArgumentList.Add("migrator"); start.ArgumentList.Add("--local-bootstrap");
        start.Environment["LOCAL_BOOTSTRAP_ADMIN_CONNECTION_FILE"] = adminFile;
        start.Environment["LOCAL_BOOTSTRAP_MIGRATOR_SECRET_FILE"] = secrets.MigratorFile;
        start.Environment["LOCAL_BOOTSTRAP_APPLICATION_SECRET_FILE"] = secrets.ApplicationFile;
        start.Environment["LocalBootstrap__DatabaseName"] = "crm";
        start.Environment["LocalBootstrap__ProjectId"] = project;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        AssertSafe(new(process.ExitCode, await stdout, await stderr), true);
        Assert.True(await Check("SELECT current_user='crm_app'", "crm_app"));
    }
    [Fact]
    public async Task Bootstrap_is_idempotent_and_restricted()
    {
        var original = File.ReadAllBytes(secrets.ApplicationFile);
        AssertSafe(await Bootstrap(), true);
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(secrets.ApplicationFile));
        Assert.Equal(0, (await MigratorProcess.RunAsync(Connection("crm_migrator"), "crm_app")).ExitCode);
        await Sql("CREATE TABLE public.sentinel(id integer); INSERT INTO public.sentinel VALUES (42)");
        AssertSafe(await Bootstrap(), true);
        Assert.True(original.AsSpan().SequenceEqual(File.ReadAllBytes(secrets.ApplicationFile)), "Secret changed during warm start.");
        Assert.True(await Check("SELECT EXISTS(SELECT FROM public.sentinel WHERE id=42)"));
        foreach (var role in new[] { "crm_app", "crm_migrator" })
            Assert.True(await Check("""
                SELECT NOT rolsuper AND NOT rolbypassrls AND NOT rolcreaterole AND NOT rolcreatedb AND NOT rolreplication
                AND NOT EXISTS(SELECT FROM pg_auth_members WHERE member=r.oid)
                AND NOT EXISTS(SELECT FROM pg_database WHERE datname=current_database() AND datdba=r.oid)
                AND NOT has_database_privilege(current_user,current_database(),'TEMPORARY')
                AND NOT has_schema_privilege(current_user,'public','CREATE') FROM pg_roles r WHERE rolname=current_user
                """, role));
        var applicationCanCreateSchema = await Check("SELECT has_database_privilege(current_user,current_database(),'CREATE')", "crm_app");
        Assert.False(applicationCanCreateSchema);
        Assert.True(await Check("SELECT has_database_privilege(current_user,current_database(),'CREATE')", "crm_migrator"));
        Assert.True(await Check("SELECT NOT EXISTS(SELECT FROM pg_database d CROSS JOIN LATERAL aclexplode(d.datacl) a WHERE d.datname=current_database() AND a.grantee=0)"));
        await AssertMigrationHistory("crm_app");
        var logs = (await database.GetLogsAsync());
        foreach (var value in new[] { File.ReadAllText(secrets.ApplicationFile), File.ReadAllText(secrets.MigratorFile) })
            Assert.False((logs.Stdout + logs.Stderr).Contains(value, StringComparison.Ordinal), "Credential appeared in database logs.");
    }
    private string CreateWorkloadSecretFiles()
    {
        var directory = secrets.DirectoryPath;
        foreach (var role in new[] { "discovery", "approval", "proof", "reconcile", "prepare", "dispatch", "restart" })
        {
            var file = Path.Combine(directory, $"crm_{role}_password");
            File.WriteAllText(file, Guid.NewGuid().ToString("N"));
            if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        return directory;
    }

    [Fact]
    public async Task Isolated_bootstrap_rejects_reused_admin_password_before_provisioning()
    {
        var directory = CreateWorkloadSecretFiles();
        var admin = new NpgsqlConnectionStringBuilder(database.GetConnectionString());
        File.WriteAllText(Path.Combine(directory, "crm_proof_password"), admin.Password!);
        AssertSafe(await Bootstrap(directory), false);
        await using var connection = new NpgsqlConnection(admin.ConnectionString);
        await connection.OpenAsync();
        await using var check = new NpgsqlCommand("""
            SELECT to_regnamespace('_local') IS NULL
              AND NOT EXISTS(SELECT FROM pg_database WHERE datname='crm')
              AND NOT EXISTS(SELECT FROM pg_roles WHERE rolname IN ('crm_app','crm_migrator','crm_proof'))
            """, connection);
        Assert.True(await check.ExecuteScalarAsync() is true);
    }

    [Theory]
    [InlineData("crm_app")]
    [InlineData("crm_migrator")]
    public async Task Isolated_bootstrap_rejects_inbound_base_role_membership(string role)
    {
        var directory = CreateWorkloadSecretFiles();
        AssertSafe(await Bootstrap(directory), true);
        Assert.Equal(0, (await MigratorProcess.RunAsync(Connection("crm_migrator"), "crm_app")).ExitCode);
        AssertSafe(await Bootstrap(directory, provision: true), true);
        await Sql($"CREATE ROLE fixture_member NOLOGIN; GRANT {role} TO fixture_member");
        Assert.True(await Check($"SELECT pg_has_role('fixture_member','{role}','SET')"));
        AssertSafe(await Bootstrap(directory), false);
        AssertSafe(await Bootstrap(directory, provision: true), false);
        Assert.True(await Check($"SELECT pg_has_role('fixture_member','{role}','SET')"));
        await Sql($"REVOKE {role} FROM fixture_member");
        AssertSafe(await Bootstrap(directory), true);
    }

    [Fact]
    public async Task Workload_bootstrap_checks_exact_grants_on_warm_restart()
    {
        var directory = CreateWorkloadSecretFiles();
        AssertSafe(await Bootstrap(directory, provision: true), false);
        await using (var maintenance = new NpgsqlConnection(database.GetConnectionString()))
        {
            await maintenance.OpenAsync();
            await using var catalog = new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_database WHERE datname='crm')", maintenance);
            Assert.False((bool)(await catalog.ExecuteScalarAsync())!);
        }
        AssertSafe(await Bootstrap(directory), true);
        AssertSafe(await Bootstrap(directory, provision: true), false);
        Assert.False(await Check("SELECT EXISTS(SELECT FROM pg_roles WHERE rolname='crm_proof')"));
        Assert.Equal(0, (await MigratorProcess.RunAsync(Connection("crm_migrator"), "crm_app")).ExitCode);
        AssertSafe(await Bootstrap(directory, provision: true), true);
        AssertSafe(await Bootstrap(directory), true);
        AssertSafe(await Bootstrap(directory, provision: true), true);
        AssertSafe(await Bootstrap(), false);
        var passwordFile = Path.Combine(directory, "crm_proof_password");
        var original = File.ReadAllText(passwordFile);
        File.WriteAllText(passwordFile, Guid.NewGuid().ToString("N"));
        AssertSafe(await Bootstrap(directory), false);
        File.WriteAllText(passwordFile, original);
        await Sql("REVOKE USAGE ON SCHEMA platform FROM crm_proof; GRANT USAGE ON SCHEMA platform TO PUBLIC");
        AssertSafe(await Bootstrap(directory), false);
        await Sql("REVOKE USAGE ON SCHEMA platform FROM PUBLIC; GRANT USAGE ON SCHEMA platform TO crm_proof");
        await Sql("GRANT SELECT ON platform.memberships TO crm_prepare");
        AssertSafe(await Bootstrap(directory), false);
        await Sql("REVOKE SELECT ON platform.memberships FROM crm_prepare");
        await Sql("REVOKE EXECUTE ON FUNCTION platform.confirm_pending_proof_key(uuid,uuid,uuid,uuid,bytea,uuid) FROM crm_proof");
        AssertSafe(await Bootstrap(directory, provision: true), false);
        Assert.False(await Check("SELECT has_function_privilege('crm_proof','platform.confirm_pending_proof_key(uuid,uuid,uuid,uuid,bytea,uuid)','EXECUTE')"));
        await Sql("GRANT EXECUTE ON FUNCTION platform.confirm_pending_proof_key(uuid,uuid,uuid,uuid,bytea,uuid) TO crm_proof,crm_dispatch");
        AssertSafe(await Bootstrap(directory), false);
        var logs = await database.GetLogsAsync();
        foreach (var file in Directory.GetFiles(directory, "crm_*_password"))
            Assert.False((logs.Stdout + logs.Stderr).Contains(File.ReadAllText(file), StringComparison.Ordinal), "Workload credential appeared in PostgreSQL logs.");
    }
    [Fact]
    public async Task Partial_bootstrap_retries_without_reset()
    {
        AssertSafe(await Bootstrap(), true);
        await Sql("CREATE TABLE public.sentinel(id int); INSERT INTO public.sentinel VALUES (42); REVOKE CONNECT ON DATABASE crm FROM crm_app");
        // Only the private durable provisioning marker permits completing grants.
        await Sql("UPDATE _local.bootstrap SET complete=false WHERE database_name='crm'", true);
        AssertSafe(await Bootstrap(), true);
        Assert.True(await Check("SELECT EXISTS(SELECT FROM public.sentinel WHERE id=42)"));
        Assert.True(await Check("SELECT current_user='crm_app'", "crm_app"));
    }
    [Fact]
    public async Task Existing_unowned_database_is_rejected()
    {
        await Sql("CREATE DATABASE crm", true);
        AssertSafe(await Bootstrap(), false);
        Assert.True(await Check("SELECT NOT EXISTS(SELECT FROM pg_roles WHERE rolname IN ('crm_app','crm_migrator'))"));
    }
    [Theory]
    [InlineData("password")]
    [InlineData("acl")]
    [InlineData("external_verifier")]
    [InlineData("membership")]
    [InlineData("schema")]
    public async Task Existing_volume_with_wrong_secret_or_acl_does_not_repair_silently(string drift)
    {
        AssertSafe(await Bootstrap(), true);
        await Sql("CREATE TABLE public.sentinel(id int); INSERT INTO public.sentinel VALUES (42)");
        if (drift == "password") File.WriteAllText(secrets.ApplicationFile, Guid.NewGuid().ToString("N"));
        if (drift == "acl") await Sql("GRANT CREATE ON DATABASE crm TO crm_app");
        if (drift == "schema") await Sql("CREATE SCHEMA platform; GRANT CREATE ON SCHEMA platform TO crm_app");
        if (drift == "external_verifier")
            await Sql("CREATE ROLE proof_key_operator LOGIN; GRANT CONNECT ON DATABASE crm TO proof_key_operator");
        if (drift == "membership") await Sql("GRANT pg_read_all_data TO crm_app");
        AssertSafe(await Bootstrap(), false);
        Assert.True(await Check("SELECT EXISTS(SELECT FROM public.sentinel WHERE id=42)"));
        if (drift == "acl") Assert.True(await Check("SELECT has_database_privilege('crm_app',current_database(),'CREATE')"));
    }
    [Theory]
    [InlineData("public_app_owner")]
    [InlineData("custom_app_owner")]
    [InlineData("platform_schema_owner")]
    [InlineData("platform_history_owner")]
    [InlineData("platform_relation_owner")]
    public async Task Warm_bootstrap_rejects_relation_or_managed_schema_ownership_drift_without_repair(string drift)
    {
        AssertSafe(await Bootstrap(), true);
        Assert.Equal(0, (await MigratorProcess.RunAsync(Connection("crm_migrator"), "crm_app")).ExitCode);
        await Sql("CREATE TABLE public.sentinel(id integer); INSERT INTO public.sentinel VALUES (42)");
        var (change, ownerPreserved) = drift switch
        {
            "public_app_owner" => (
                "ALTER TABLE public.sentinel OWNER TO crm_app",
                "SELECT relowner=(SELECT oid FROM pg_roles WHERE rolname='crm_app') FROM pg_class WHERE oid='public.sentinel'::regclass"),
            "custom_app_owner" => (
                "CREATE SCHEMA fixture; CREATE TABLE fixture.drift(id integer); ALTER TABLE fixture.drift OWNER TO crm_app",
                "SELECT relowner=(SELECT oid FROM pg_roles WHERE rolname='crm_app') FROM pg_class WHERE oid='fixture.drift'::regclass"),
            "platform_schema_owner" => (
                "CREATE ROLE unrelated_owner NOLOGIN; ALTER SCHEMA platform OWNER TO unrelated_owner",
                "SELECT nspowner=(SELECT oid FROM pg_roles WHERE rolname='unrelated_owner') FROM pg_namespace WHERE nspname='platform'"),
            "platform_history_owner" => (
                "CREATE ROLE unrelated_owner NOLOGIN; ALTER TABLE platform.\"__EFMigrationsHistory\" OWNER TO unrelated_owner",
                "SELECT relowner=(SELECT oid FROM pg_roles WHERE rolname='unrelated_owner') FROM pg_class WHERE oid='platform.\"__EFMigrationsHistory\"'::regclass"),
            "platform_relation_owner" => (
                "CREATE TABLE platform.drift(id integer)",
                "SELECT relowner=(SELECT oid FROM pg_roles WHERE rolname='postgres') FROM pg_class WHERE oid='platform.drift'::regclass"),
            _ => throw new ArgumentOutOfRangeException(nameof(drift))
        };
        await Sql(change);
        Assert.True(await Check(ownerPreserved));
        AssertSafe(await Bootstrap(), false);
        Assert.True(await Check(ownerPreserved), "Bootstrap silently repaired relation/schema ownership.");
        Assert.True(await Check("SELECT count(*)=1 AND min(id)=42 FROM public.sentinel"));
        await AssertMigrationHistory();
    }

}
