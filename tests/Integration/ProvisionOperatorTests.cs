using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Integration.Fixtures;
using Npgsql;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed partial class InstallationChallengeWorkerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Enrolled_operator_replays_lost_commit_and_writes_one_scoped_key(bool rotation)
    {
        var intent = Guid.NewGuid();
        var payload = RandomNumberGenerator.GetBytes(rotation ? 32 : 256 * 1024);
        Guid? previous = null;
        if (rotation)
        {
            var approved = await ApproveAsync();
            await using var receiver = SignedReceiver(() => Task.CompletedTask);
            await receiver.StartAsync();
            await using var worker = await WorkerLogin();
            var dispatch = new InstallationChallengeWorker(worker, receiver.Policy(privateOrigin: true));
            Assert.Equal("INSTALLATION_ACTIVATED", (await dispatch.ProcessAsync(tenant, default)).Reason);
            previous = Assert.IsType<Guid>(await Sql("SELECT credential_reference FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2", tenant, approved));
        }
        var role = "Enrolled_Provisioner";
        var settings = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString)
        { Username = role, Password = Guid.NewGuid().ToString("N"), Pooling = false };
        await using var admin = new NpgsqlConnection(postgres.AdminConnectionString);
        await admin.OpenAsync();
        await PostgresFixture.ExecuteAsync(admin, $"""
            CREATE ROLE "Enrolled_Provisioner" LOGIN PASSWORD '{settings.Password}';
            GRANT CONNECT ON DATABASE {PostgresFixture.Quote(postgres.DatabaseName)} TO "Enrolled_Provisioner";
            GRANT USAGE ON SCHEMA platform TO "Enrolled_Provisioner";
            GRANT EXECUTE ON FUNCTION platform.operator_provision_intent(uuid,uuid,uuid,bytea,uuid) TO "Enrolled_Provisioner";
            """);
        await Sql("""
            INSERT INTO integration.operator_provision_scopes(login_oid,login_name,tenant_id,installation_id,operation_id,issuer,subject,predecessor)
            VALUES ('"Enrolled_Provisioner"'::regrole::oid,'Enrolled_Provisioner',$1,$2,$3,'issuer','subject',$4::uuid)
            """, tenant, installation, intent, (object?)previous ?? DBNull.Value);
        if (!rotation)
        {
            await Sql("INSERT INTO integration.install_requests(tenant_id,request_key,manifest_url,installation_id,actor_issuer,actor_subject) VALUES($1,$2,'https://fixture.example/manifest',$3,'issuer','subject')", tenant, Guid.NewGuid(), installation);
            await Sql("INSERT INTO integration.discovery_work(tenant_id,installation_id) VALUES($1,$2)", tenant, installation);
        }
        Assert.Equal(false, await Sql("""
            SELECT EXISTS(SELECT FROM pg_proc p WHERE p.pronamespace='platform'::regnamespace
                AND p.proname<>'operator_provision_intent' AND has_function_privilege('Enrolled_Provisioner',p.oid,'EXECUTE'))
            """));
        var folder = Directory.CreateTempSubdirectory("provision-cli-");
        var env = new Dictionary<string, string?>();
        void Mount(string name, byte[] bytes)
        {
            var file = Path.Combine(folder.FullName, name);
            File.WriteAllBytes(file, bytes);
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            env["Provision__" + name] = file;
        }
        Task<MigratorProcess.Result> Run(string verb, Guid t, Guid i) => MigratorProcess.RunAsync(null, null,
            arguments: [verb, t.ToString(), i.ToString(), intent.ToString()], environment: env, provisionOperator: true);
        string Reason(MigratorProcess.Result failed)
        {
            Assert.Equal(1, failed.ExitCode);
            using var diag = JsonDocument.Parse(failed.StandardError);
            Assert.NotEqual(Guid.Empty, diag.RootElement.GetProperty("correlationId").GetGuid());
            return diag.RootElement.GetProperty("reasonToken").GetString()!;
        }
        try
        {
            Mount("DatabaseFile", Encoding.UTF8.GetBytes(settings.ConnectionString));
            Mount("MacKeyFile", key);
            Mount("ProvisionedKeyFile", payload);
            Assert.Equal("PROVISION_INVALID", Reason(await Run("unsupported", tenant, installation)));
            Mount("ProvisionedKeyFile", new byte[256 * 1024 + 1]);
            Assert.Equal("PROVISION_FILE_TOO_LARGE", Reason(await Run("stage",tenant,installation)));
            Assert.Equal(0L, await Sql("SELECT count(*) FROM integration.credential_bindings WHERE tenant_id=$1 AND operation_id=$2",tenant,intent));
            Mount("ProvisionedKeyFile", payload);
            var otherTenant = Guid.NewGuid();
            var otherInstallation = Guid.NewGuid();
            await Sql("SELECT platform.create_tenant_with_owner($1,'Other','issuer','subject','test')", otherTenant);
            await Sql("SELECT set_config('crm.tenant_id',$1,false)", otherTenant.ToString());
            await Sql("INSERT INTO integration.installations(tenant_id,id) VALUES($1,$2)", otherTenant, otherInstallation);
            await Sql("SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
            Assert.Equal("PROVISION_NOT_FOUND", Reason(await Run("stage", otherTenant, otherInstallation)));
            Assert.Equal("PROVISION_NOT_FOUND", Reason(await Run("stage", Guid.NewGuid(), installation)));
            Assert.Equal("PROVISION_NOT_FOUND", Reason(await Run("stage", tenant, Guid.NewGuid())));
            await PostgresFixture.ExecuteAsync(admin, "GRANT EXECUTE ON FUNCTION platform.confirm_pending_proof_key(uuid,uuid,uuid,uuid,bytea,uuid) TO \"Enrolled_Provisioner\"");
            Assert.Equal("PROVISION_NOT_FOUND", Reason(await Run("stage", tenant, installation)));
            await PostgresFixture.ExecuteAsync(admin, "REVOKE EXECUTE ON FUNCTION platform.confirm_pending_proof_key(uuid,uuid,uuid,uuid,bytea,uuid) FROM \"Enrolled_Provisioner\"");
            await Sql("""
                CREATE FUNCTION integration.hold_stage_commit() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN PERFORM pg_advisory_xact_lock(69231); RETURN NULL; END $$;
                CREATE CONSTRAINT TRIGGER hold_stage_commit AFTER INSERT ON integration.credential_bindings
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION integration.hold_stage_commit()
                """);
            await PostgresFixture.ExecuteAsync(admin, "SELECT pg_advisory_lock(69231)");
            await using var gate = new PostgresReplyGate(settings.Port);
            var proxied = new NpgsqlConnectionStringBuilder(settings.ConnectionString) { Host = "127.0.0.1", Port = gate.Port };
            Mount("DatabaseFile", Encoding.UTF8.GetBytes(proxied.ConnectionString));
            var lost = Run("stage", tenant, installation);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using var blocked = new NpgsqlCommand("""
                SELECT EXISTS(SELECT FROM pg_stat_activity WHERE usename='Enrolled_Provisioner'
                    AND pg_backend_pid()=ANY(pg_blocking_pids(pid)) AND lower(trim(query)) LIKE 'commit%')
                """, admin);
            while (await blocked.ExecuteScalarAsync(timeout.Token) is not true) await Task.Delay(25, timeout.Token);
            gate.HoldReplies();
            await PostgresFixture.ExecuteAsync(admin, "SELECT pg_advisory_unlock(69231)");
            await gate.ReplyWithheld.WaitAsync(timeout.Token);
            gate.Disconnect();
            Assert.Equal("PROVISION_COMMIT_UNKNOWN", Reason(await lost));
            Mount("DatabaseFile", Encoding.UTF8.GetBytes(settings.ConnectionString));
            var staged = await Run("stage", tenant, installation);
            Assert.Equal(0, staged.ExitCode);
            using var result = JsonDocument.Parse(staged.StandardOutput);
            var reference = SecretReference.Restore(result.RootElement.GetProperty("referenceId").GetGuid());
            Mount("ProvisionedKeyFile", RandomNumberGenerator.GetBytes(32));
            Assert.Equal("PROVISION_SCOPE_CONFLICT", Reason(await Run("stage", tenant, installation)));
            Mount("ProvisionedKeyFile", payload);
            File.SetUnixFileMode(env["Provision__ProvisionedKeyFile"]!, UnixFileMode.UserRead | UnixFileMode.GroupRead);
            Assert.Equal("PROVISION_CONFIGURATION_UNAVAILABLE", Reason(await Run("stage", tenant, installation)));
            File.SetUnixFileMode(env["Provision__ProvisionedKeyFile"]!, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            env["Provision__BaoOrigin"] = bao.Address.ToString();
            env["Provision__AppRole"] = "operation-writer";
            Mount("CaFile", Encoding.ASCII.GetBytes(bao.Authority.ExportCertificatePem()));
            env["SSL_CERT_FILE"] = env["Provision__CaFile"];
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var credentials = await ExactPathCredentialsAsync(reference, "operation-writer", true);
                Mount("RoleIdFile", Encoding.UTF8.GetBytes(credentials.RoleId));
                Mount("WrappingTokenFile", Encoding.UTF8.GetBytes(credentials.Wrapper));
                var applied = await Run("apply", tenant, installation);
                Assert.Equal(0, applied.ExitCode);
                using var appliedJson = JsonDocument.Parse(applied.StandardOutput);
                Assert.Equal("PROOF_KEY_CONFIRMATION_REQUIRED", appliedJson.RootElement.GetProperty("status").GetString());
                Assert.DoesNotContain(Convert.ToBase64String(payload), applied.StandardOutput + applied.StandardError);
            }
            var stored = await Store(tenant, installation, SecretDirection.Inbound).ReadAsync(reference, default);
            Assert.Equal(1, stored.Version);
            Assert.Equal(intent, stored.OperationId);
            Assert.True(CryptographicOperations.FixedTimeEquals(payload, stored.Value.Span));
            Assert.Equal("pending", await Sql("SELECT status FROM integration.credential_bindings WHERE tenant_id=$1 AND reference_id=$2", tenant, reference.Id));
            var proofCredentials = await ReadOnlyChallengeCredentialsAsync(reference);
            using var proofIdentity = new OpenBaoIdentity(bao.Address, bao.Authority, "challenge-reader", proofCredentials.RoleId, proofCredentials.Wrapper);
            await using var proofDb = await ProofConfirmationLogin();
            var verifier = new PendingProofKeyVerifier(proofDb, (t, i, d) => new OpenBaoSecretStore(proofIdentity, t, i, d,
                NullLogger<OpenBaoSecretStore>.Instance), key);
            Assert.Equal("proof_ready", (await verifier.ConfirmAsync(tenant, installation, reference.Id, intent, payload, default)).State);
            if (rotation)
            {
                var challenge = Assert.IsType<Guid>(await Sql("SELECT operation_id FROM integration.installation_challenges WHERE tenant_id=$1 AND credential_reference=$2", tenant, reference.Id));
                Assert.Equal("CHALLENGE_PREPARED", (await PrepareAsync(challenge)).Reason);
                await using var receiver = SignedReceiver(() => Task.CompletedTask, intent, payload);
                await receiver.StartAsync();
                await using var worker = await WorkerLogin();
                var dispatch = new InstallationChallengeWorker(worker, receiver.Policy(privateOrigin: true));
                Assert.Equal("INSTALLATION_ACTIVATED", (await dispatch.ProcessAsync(tenant, default)).Reason);
                Assert.Equal(0, (await Run("stage", tenant, installation)).ExitCode);
            }
        }
        finally { folder.Delete(true); }
    }
}
