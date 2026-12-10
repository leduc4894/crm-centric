using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.Infrastructure.Persistence;
using Npgsql;
using NSec.Cryptography;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed partial class InstallationChallengeWorkerTests : SecretStoreIntegrationFixture
{
    [Fact]
    public async Task Invalid_private_route_preserves_the_prepared_challenge_budget()
    {
        var op = await ApproveAsync();
        var file = Path.GetTempFileName();
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var database = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString)
                { Username = "isolated_challenge", Password = dispatchPassword, Pooling = false };
            await File.WriteAllTextAsync(file, database.ConnectionString);
            var poll = await MigratorProcess.RunAsync(null, null, discoveryWorker: true, arguments: ["challenge-poll", tenant.ToString()],
                environment: new Dictionary<string,string?>
                {
                    ["Integrations__InstallationProtocol"] = "enabled", ["ChallengeDispatch__DatabaseFile"] = file,
                    ["Integrations__PrivateHttpsNetworks"] = "https://demo.example.net 0.0.0.0/0"
                });
            Assert.Equal(1, poll.ExitCode);
            using var result = JsonDocument.Parse(poll.StandardError);
            Assert.Equal("CHALLENGE_CONFIGURATION_INVALID", result.RootElement.GetProperty("reasonToken").GetString());
            Assert.NotEqual(Guid.Empty, result.RootElement.GetProperty("correlationId").GetGuid());
            Assert.Equal(0, await Sql("SELECT attempts FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2", tenant, op));
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("valid", "INSTALLATION_ACTIVATED")]
    [InlineData("wrong", "CHALLENGE_PROOF_INVALID")]
    [InlineData("malformed", "CHALLENGE_RESPONSE_INVALID")]
    [InlineData("reject", "CHALLENGE_ENDPOINT_REJECTED")]
    [InlineData("exhaust", "CHALLENGE_RETRIES_EXHAUSTED")]
    [InlineData("expire", "CHALLENGE_EXPIRED")]
    public async Task Isolated_verifier_consumes_or_remediates_real_receiver_result(string scenario, string expected)
    {
        var op = await ApproveAsync(separateProcess: scenario == "valid");
        await using var workerDb = await WorkerLogin();
        var fields = new[] { "tenantId", "installationId", "challengeId", "source", "keyId", "origin", "manifestHash", "nonce", "issuedAt", "expiresAt" };
        await using var remote = scenario=="valid" ? SignedReceiver(async () =>
        {
            Assert.Equal(0L, await Sql("SELECT count(*) FROM pg_stat_activity WHERE usename='isolated_challenge' AND xact_start IS NOT NULL"));
        }) : new ManifestHttpsFixture(async ctx =>
        {
            if (scenario == "reject") { ctx.Response.StatusCode = 403; return; }
            if (scenario == "exhaust") { ctx.Response.StatusCode = 503; ctx.Response.Headers.RetryAfter = "0"; return; }
            using var request = await JsonDocument.ParseAsync(ctx.Request.Body);
            var doc = request.RootElement;
            Assert.Equal(tenant, doc.GetProperty("tenantId").GetGuid());
            Assert.Equal(installation, doc.GetProperty("installationId").GetGuid());
            Assert.Equal(operation.ToString(), doc.GetProperty("keyId").GetString());
            var frame = "crm-install-proof-v1\n" + string.Join('\n', fields.Select(f => doc.GetProperty(f).ToString())) + "\n";
            var signed = HMACSHA256.HashData(scenario == "wrong" ? new byte[32] : value, Encoding.ASCII.GetBytes(frame));
            ctx.Response.ContentType = "application/json";
            var result = JsonSerializer.Serialize(new { challengeId = doc.GetProperty("challengeId").GetGuid(), proof = Convert.ToHexStringLower(signed) });
            await ctx.Response.WriteAsync(scenario == "malformed" ? "{}" : result);
        });
        await remote.StartAsync();
        var reference = SecretReference.Restore((Guid)(await Sql("SELECT credential_reference FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2", tenant, op))!);
        var service = new InstallationChallengeWorker(workerDb, remote.Policy(privateOrigin: scenario == "valid"));
        if (scenario == "expire")
            await Sql("UPDATE integration.installation_challenges SET issued_at=0,expires_at=300 WHERE tenant_id=$1 AND operation_id=$2", tenant, op);
        if (scenario == "exhaust")
        {
            Assert.Equal("CHALLENGE_RETRY_PENDING", (await service.ProcessAsync(tenant, default)).Reason);
            Assert.Equal("CHALLENGE_RETRY_PENDING", (await service.ProcessAsync(tenant, default)).Reason);
        }
        var outcome = await service.ProcessAsync(tenant, default);
        Assert.Equal(expected, outcome.Reason);
        Assert.Equal(op, outcome.OperationId);
        Assert.NotEqual(Guid.Empty, outcome.CorrelationId);
        Assert.Equal(scenario == "expire" ? 0 : scenario == "exhaust" ? 3 : 1, remote.Requests);
        Assert.Equal("CHALLENGE_IDLE", (await service.ProcessAsync(tenant, default)).Reason);
        Assert.Equal(scenario == "valid" ? "active" : "pending_approval", await Sql("SELECT state FROM integration.installations WHERE tenant_id=$1 AND id=$2", tenant, installation));
        Assert.Equal(scenario == "valid" ? "active" : "proof_ready", await Sql("SELECT status FROM integration.credential_bindings WHERE tenant_id=$1 AND operation_id=$2", tenant, operation));
        if (scenario == "valid")
        {
            var active = await new SecretLifecycle(database, Store, Service()).ReadAsync("issuer", "subject", tenant, installation, reference, default);
            Assert.Equal(SecretStatus.Success, active.Status);
            Assert.True(CryptographicOperations.FixedTimeEquals(value, active.Value.Span));
        }
        Assert.Equal(scenario == "valid" ? 0L : 1L, await Sql("SELECT count(*) FROM integration.challenge_remediations WHERE tenant_id=$1 AND operation_id=$2 AND reason=$3", tenant, op, expected));
    }

    [Fact]
    public async Task Reapproval_requires_a_new_OpenBao_binding_and_signed_challenge()
    {
        var first = await ApproveAsync();
        await using var db = await WorkerLogin();
        await using var receiver = SignedReceiver(() => Task.CompletedTask);
        await receiver.StartAsync();
        Assert.Equal("INSTALLATION_ACTIVATED", (await new InstallationChallengeWorker(db, receiver.Policy(privateOrigin: true))
            .ProcessAsync(tenant, default)).Reason);
        var oldRegistration = Guid.NewGuid();
        var oldIssuer = Guid.NewGuid();
        await Sql("INSERT INTO integration.outbound_issuers(id,issuer) VALUES($1,'https://issuer.example/realm')",oldIssuer);
        await Sql("""
            INSERT INTO integration.outbound_registrations(id,tenant_id,installation_id,purpose,issuer_id,client_id,audience,scopes,receiver_key)
            VALUES($1,$2,$3,'panel',$4,'unstaged','demo',ARRAY['demo.panel.read'],$5)
            """,oldRegistration,tenant,installation,oldIssuer,key);
        Assert.Equal("DISABLED", await Sql("SELECT platform.disable_installation($1,$2,4,'issuer','subject','disable')", tenant, installation));
        const string reopen = "SELECT platform.request_installation_reapproval($1,$2,$3,'issuer','subject','reopen')";
        Assert.Equal("PENDING_APPROVAL", await Sql(reopen, tenant, installation, 5L));
        Assert.Equal("VERSION_CONFLICT", await Sql(reopen, tenant, installation, 5L));
        Assert.Equal("PENDING_APPROVAL", await Sql(reopen, tenant, installation, 6L));
        Assert.Equal(1L, await Sql("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.reapproval_requested'", tenant, installation));
        const string approve = """
            SELECT platform.commit_install_approval($1,$2,6,'issuer','subject',sha256(e.manifest),ARRAY['demo.panel.read'],
                e.source,e.origin,e.manifest,e.sidecar,e.module,e.signing_key,e.anchor_revision,e.fingerprint,$3,gen_random_uuid())
            FROM platform.approval_evidence($1,$2,6,'issuer','subject') e
            """;
        Assert.Equal("INSTALLATION_PROOF_KEY_UNAVAILABLE", await Sql(approve, tenant, installation, RandomNumberGenerator.GetBytes(32)));
        var intent = Guid.NewGuid();
        var fresh = RandomNumberGenerator.GetBytes(32);
        var staged = await Service().ProvisionAsync("issuer", "subject", tenant, installation, SecretDirection.Inbound, intent, fresh, default);
        var reference = Assert.IsType<SecretReference>(staged.Reference);
        await using var authority = NpgsqlDataSource.Create(postgres.MigrationConnectionString);
        var confirmed = await new PendingProofKeyVerifier(authority, Store, key).ConfirmAsync(tenant, installation, reference.Id, intent, fresh, default);
        Assert.Equal("proof_ready", confirmed.State);
        Assert.StartsWith("{", Assert.IsType<string>(await Sql(approve, tenant, installation, RandomNumberGenerator.GetBytes(32))));
        var next = Assert.IsType<Guid>(await Sql("SELECT operation_id FROM integration.installation_challenges WHERE tenant_id=$1 AND credential_reference=$2", tenant, reference.Id));
        Assert.NotEqual(first, next);
        Assert.Equal("CHALLENGE_PREPARED", (await PrepareAsync(next)).Reason);
        await using var freshReceiver = SignedReceiver(() => Task.CompletedTask, intent, fresh);
        await freshReceiver.StartAsync();
        Assert.Equal("INSTALLATION_ACTIVATED", (await new InstallationChallengeWorker(db, freshReceiver.Policy(privateOrigin: true))
            .ProcessAsync(tenant, default)).Reason);
        Assert.Equal("revoked", await Sql("SELECT status FROM integration.credential_bindings WHERE tenant_id=$1 AND operation_id=$2", tenant, operation));
        Assert.Equal(next, await Sql("SELECT active_proof_operation FROM integration.installations WHERE tenant_id=$1 AND id=$2", tenant, installation));
        Assert.Equal(true,await Sql("SELECT disabled FROM integration.outbound_registrations WHERE id=$1",oldRegistration));
        Assert.Equal(oldRegistration,await Sql("SELECT registration_id FROM integration.outbound_retirements WHERE registration_id=$1 AND attested_at IS NULL",oldRegistration));
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(postgres.MigrationConnectionString,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options;
        await using var migration = new PlatformDbContext(options);
        var blocked = await Assert.ThrowsAsync<PostgresException>(() => migration.GetService<IMigrator>().MigrateAsync("20261201040000_OperatorProvisionAuthority"));
        Assert.Equal("P0001", blocked.SqlState);
        Assert.Equal("DIRECT_ACTION_LIST_ROLLBACK_UNSAFE", blocked.MessageText);
        Assert.Equal(1L, await Sql("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.reapproval_requested'", tenant, installation));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("wrong-key")]
    [InlineData("revoke-in-flight")]
    [InlineData("supersede")]
    public async Task Receipt_rotation_stages_only_the_replacement_for_operator_confirmation(string scenario)
    {
        var historicalOperation = Guid.NewGuid();
        var historical = await Service().ProvisionAsync("issuer", "subject", tenant, installation, SecretDirection.Inbound,
            historicalOperation, RandomNumberGenerator.GetBytes(32), default);
        var unrelated = Assert.IsType<SecretReference>(historical.Reference);
        var approved = await ApproveAsync();
        await using var db = await WorkerLogin();
        await using var receiver = SignedReceiver(() => Task.CompletedTask);
        await receiver.StartAsync();
        var worker = new InstallationChallengeWorker(db, receiver.Policy(privateOrigin: true));
        Assert.Equal("INSTALLATION_ACTIVATED", (await worker.ProcessAsync(tenant, default)).Reason);
        var previous = SecretReference.Restore((Guid)(await Sql(
            "SELECT credential_reference FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2", tenant, approved))!);
        var lifecycle = new SecretLifecycle(database, Store, Service());
        var replacement = Guid.NewGuid();
        var fresh = RandomNumberGenerator.GetBytes(32);
        var staged = await lifecycle.RotateAsync("issuer", "subject", tenant, installation, previous,
            SecretDirection.Inbound, replacement, fresh, default);
        Assert.Equal("PROOF_KEY_CONFIRMATION_REQUIRED", staged.Reason);
        var reference = Assert.IsType<SecretReference>(staged.Reference);
        await using var authority = await ProofConfirmationLogin();
        async Task<ProvisionResult> Confirm(SecretReference target, Guid intent, byte[] provisionedKey)
        {
            var credentials = await ReadOnlyChallengeCredentialsAsync(target);
            using var identity = new OpenBaoIdentity(bao.Address, bao.Authority, "challenge-reader", credentials.RoleId, credentials.Wrapper);
            var verifier = new PendingProofKeyVerifier(authority, (t,i,d) =>
                new OpenBaoSecretStore(identity, t, i, d, NullLogger<OpenBaoSecretStore>.Instance), key);
            return await verifier.ConfirmAsync(tenant, installation, target.Id, intent, provisionedKey, default);
        }
        Assert.Equal("proof_ready", (await Confirm(reference, replacement, fresh)).State);
        Assert.Equal("rotation_verifier", await Sql("SELECT proof_confirmed_by FROM integration.credential_bindings WHERE tenant_id=$1 AND reference_id=$2", tenant, reference.Id));
        Assert.Equal(SecretStatus.Denied, (await lifecycle.ReadAsync("issuer", "subject", tenant, installation, reference, default)).Status);
        Assert.Equal(SecretStatus.Success, (await lifecycle.ReadAsync("issuer", "subject", tenant, installation, previous, default)).Status);
        var rotation = Assert.IsType<Guid>(await Sql(
            "SELECT operation_id FROM integration.installation_challenges WHERE tenant_id=$1 AND credential_reference=$2 AND status='pending'", tenant, reference.Id));
        Assert.Equal("CHALLENGE_PREPARED", (await PrepareAsync(rotation)).Reason);
        if (scenario == "supersede")
        {
            Assert.Equal("revoked", (await lifecycle.RevokeAsync("issuer", "subject", tenant, installation, reference, default)).State);
            var next = Guid.NewGuid();
            var nextKey = RandomNumberGenerator.GetBytes(32);
            var nextIntent = await lifecycle.RotateAsync("issuer", "subject", tenant, installation, previous, SecretDirection.Inbound, next, nextKey, default);
            var nextRef = Assert.IsType<SecretReference>(nextIntent.Reference);
            Assert.Equal("proof_ready", (await Confirm(nextRef, next, nextKey)).State);
            Assert.Equal("invalidated", await Sql("SELECT status FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2", tenant, rotation));
            Assert.Equal(true, await Sql("""
                SELECT m.successor_operation=j.operation_id FROM integration.challenge_remediations m JOIN integration.installation_challenges j
                  ON (m.tenant_id,m.operation_id)=(j.tenant_id,j.predecessor_operation) WHERE m.tenant_id=$1 AND m.operation_id=$2 AND j.credential_reference=$3
                """, tenant, rotation, nextRef.Id));
            return;
        }
        await using var replacementReceiver = SignedReceiver(async () =>
        {
            if (scenario == "revoke-in-flight")
                Assert.Equal("revoked", (await lifecycle.RevokeAsync("issuer", "subject", tenant, installation, previous, default)).State);
        }, replacement, scenario == "wrong-key" ? value : fresh);
        await replacementReceiver.StartAsync();
        var rotationWorker = new InstallationChallengeWorker(db, replacementReceiver.Policy(privateOrigin: true));
        var outcome = await rotationWorker.ProcessAsync(tenant, default);
        if (scenario != "valid")
        {
            Assert.Equal(scenario == "wrong-key" ? "CHALLENGE_PROOF_INVALID" : "CHALLENGE_BINDING_INVALID", outcome.Reason);
            Assert.Equal(SecretStatus.Denied, (await lifecycle.ReadAsync("issuer", "subject", tenant, installation, reference, default)).Status);
            Assert.Equal(scenario == "wrong-key" ? SecretStatus.Success : SecretStatus.Denied,
                (await lifecycle.ReadAsync("issuer", "subject", tenant, installation, previous, default)).Status);
            return;
        }
        Assert.Equal("INSTALLATION_ACTIVATED", outcome.Reason);
        var bindings = new SecretBindingStore(database);
        Assert.Equal("ineligible", (await bindings.LookupInboundAsync(installation, historicalOperation.ToString(), default)).Binding?.Status);
        Assert.Equal("ineligible", (await bindings.ReadAsync("issuer", "subject", tenant, installation, unrelated, default)).Binding?.Status);
        Assert.Equal(SecretStatus.Denied, (await lifecycle.ReadAsync("issuer", "subject", tenant, installation, unrelated, default)).Status);
        Assert.Equal("active", (await bindings.LookupInboundAsync(installation, replacement.ToString(), default)).Binding?.Status);
        Assert.Equal("active", (await bindings.LookupInboundAsync(installation, operation.ToString(), default)).Binding?.Status);
        Assert.Equal(SecretStatus.Success, (await lifecycle.ReadAsync("issuer", "subject", tenant, installation, reference, default)).Status);
        Assert.Equal(true, await Sql("""
            SELECT expires_at BETWEEN clock_timestamp()+interval '23 hours 59 minutes' AND clock_timestamp()+interval '24 hours'
            FROM integration.credential_bindings WHERE tenant_id=$1 AND reference_id=$2
            """, tenant, previous.Id));
        Assert.Equal(SecretStatus.Success, (await lifecycle.ReadAsync("issuer", "subject", tenant, installation, previous, default)).Status);
        await Sql("UPDATE integration.credential_bindings SET expires_at=clock_timestamp() WHERE tenant_id=$1 AND reference_id=$2", tenant, previous.Id);
        Assert.Equal(SecretStatus.Denied, (await lifecycle.ReadAsync("issuer", "subject", tenant, installation, previous, default)).Status);
        Assert.Equal(SecretStatus.Success, (await lifecycle.ReadAsync("issuer", "subject", tenant, installation, reference, default)).Status);
    }

    [Fact]
    public async Task Dispatch_login_cannot_declare_verified_without_receiver_evidence()
    {
        var op = await ApproveAsync();
        await using var db = await WorkerLogin();
        await using var conn = await db.OpenConnectionAsync();
        await using var scope = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,false)", conn);
        scope.Parameters.AddWithValue(tenant.ToString()); await scope.ExecuteScalarAsync();
        await using var reserve = new NpgsqlCommand("SELECT lease FROM platform.reserve_initial_challenge($1,gen_random_uuid())", conn);
        reserve.Parameters.AddWithValue(tenant);
        var fence = Assert.IsType<Guid>(await reserve.ExecuteScalarAsync());
        await using var forge = new NpgsqlCommand("SELECT platform.finish_initial_challenge($1,$2,$3,'CHALLENGE_VERIFIED',0,gen_random_uuid())", conn);
        forge.Parameters.AddWithValue(tenant); forge.Parameters.AddWithValue(op); forge.Parameters.AddWithValue(fence);
        Assert.Equal("CHALLENGE_STALE", await forge.ExecuteScalarAsync());
        Assert.Equal("pending_approval", await Sql("SELECT state FROM integration.installations WHERE tenant_id=$1 AND id=$2", tenant, installation));
    }

    [Fact]
    public async Task Overlapping_or_settable_roles_cannot_prepare_or_consume()
    {
        var op = await ApproveAsync();
        await using var worker = await WorkerLogin();
        Assert.Equal(false, await Sql("SELECT has_function_privilege('isolated_challenge','platform.initial_challenge_preparation(uuid,uuid)','EXECUTE')"));
        var denied = await Assert.ThrowsAsync<PostgresException>(() => DispatchSql("SELECT * FROM platform.initial_challenge_preparation($1,$2)", tenant, op));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        await using var admin = new NpgsqlConnection(postgres.AdminConnectionString);
        await admin.OpenAsync();
        await PostgresFixture.ExecuteAsync(admin, "GRANT proof_preparer TO isolated_challenge WITH INHERIT FALSE, SET TRUE");
        var overlap = await Assert.ThrowsAsync<PostgresException>(() => DispatchSql("SELECT lease FROM platform.reserve_initial_challenge($1,gen_random_uuid())", tenant));
        Assert.Equal("CHALLENGE_AUTHORITY_DENIED", overlap.MessageText);
        Assert.Equal("CHALLENGE_AUTHORITY_DENIED", await DispatchSql("SELECT platform.consume_initial_challenge($1,$2,$3,$4,gen_random_uuid())",
            tenant, op, Guid.NewGuid(), new byte[32]));
        await using var disguised = await worker.OpenConnectionAsync();
        await PostgresFixture.ExecuteAsync(disguised, "SET ROLE proof_preparer");
        await using var seal = new NpgsqlCommand("SELECT platform.seal_initial_challenge($1,$2,$3,$4,$5,$6,$7)", disguised);
        foreach (var arg in new object[] { tenant, op, Guid.NewGuid(), operation, new byte[32], new[] { Guid.NewGuid() }, new[] { new byte[32] } }) seal.Parameters.AddWithValue(arg);
        Assert.Equal("CHALLENGE_AUTHORITY_DENIED", await seal.ExecuteScalarAsync());
        Assert.Equal(0, await Sql("SELECT attempts FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2", tenant, op));
    }

    [Fact]
    public async Task Ticket_for_one_fence_does_not_authorize_another_fence()
    {
        var op = await ApproveAsync();
        var first = Assert.IsType<Guid>(await DispatchSql("SELECT lease FROM platform.reserve_initial_challenge($1,gen_random_uuid())", tenant));
        var frame = Assert.IsType<string>(await Sql("""
            SELECT concat_ws(chr(10),'crm-install-proof-v1',tenant_id,installation_id,challenge_id,source,key_id,origin,
                encode(manifest_hash,'hex'),encode(nonce,'hex'),issued_at,expires_at)||chr(10)
            FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2
            """, tenant, op));
        var proof = HMACSHA256.HashData(value, Encoding.ASCII.GetBytes(frame));
        var oldTicket = InstallationChallenge.AttemptTicket(op, first, proof);
        var observed = (byte[])(await DispatchSql("SELECT commitment FROM platform.initial_challenge_evidence($1,$2,$3)", tenant, op, first))!;
        Assert.True(CryptographicOperations.FixedTimeEquals(SHA256.HashData(oldTicket), observed));
        Assert.False(CryptographicOperations.FixedTimeEquals(oldTicket, observed));
        Assert.Equal("CHALLENGE_RETRY_PENDING", await DispatchSql("SELECT platform.finish_initial_challenge($1,$2,$3,'CHALLENGE_RETRY_PENDING',0,gen_random_uuid())", tenant, op, first));
        var second = Assert.IsType<Guid>(await DispatchSql("SELECT lease FROM platform.reserve_initial_challenge($1,gen_random_uuid())", tenant));
        Assert.Equal("CHALLENGE_STALE", await DispatchSql("SELECT platform.consume_initial_challenge($1,$2,$3,$4,gen_random_uuid())", tenant, op, first, oldTicket));
        Assert.Equal("CHALLENGE_PROOF_INVALID", await DispatchSql("SELECT platform.consume_initial_challenge($1,$2,$3,$4,gen_random_uuid())", tenant, op, second, oldTicket));
        Assert.Equal("pending_approval", await Sql("SELECT state FROM integration.installations WHERE tenant_id=$1 AND id=$2", tenant, installation));
    }

    [Fact]
    public async Task Crashed_claims_spend_the_budget_and_stale_fences_cannot_complete()
    {
        var op = await ApproveAsync();
        var fences = new List<Guid>();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var fence = (Guid)(await DispatchSql("SELECT lease FROM platform.reserve_initial_challenge($1,gen_random_uuid())", tenant))!;
            fences.Add(fence);
            Assert.Null(await DispatchSql("SELECT operation_id FROM platform.reserve_initial_challenge($1,gen_random_uuid())", tenant));
            await Sql("UPDATE integration.installation_challenges SET lease_until=clock_timestamp() WHERE tenant_id=$1 AND operation_id=$2", tenant, op);
        }
        Assert.Equal(3, fences.Distinct().Count());
        Assert.Equal("CHALLENGE_STALE", await DispatchSql("SELECT platform.finish_initial_challenge($1,$2,$3,'CHALLENGE_VERIFIED',0,gen_random_uuid())", tenant, op, fences[0]));
        Assert.Equal("CHALLENGE_RETRIES_EXHAUSTED", await DispatchSql("SELECT outcome FROM platform.reserve_initial_challenge($1,gen_random_uuid())", tenant));
        Assert.Equal(1L, await Sql("SELECT count(*) FROM integration.challenge_remediations WHERE tenant_id=$1 AND operation_id=$2", tenant, op));
    }

    [Fact]
    public async Task Failed_operation_can_restart_once_with_a_fresh_confirmed_key()
    {
        var failed = await ApproveAsync();
        var fence = (Guid)(await DispatchSql("SELECT lease FROM platform.reserve_initial_challenge($1,gen_random_uuid())", tenant))!;
        Assert.Equal("CHALLENGE_PROOF_INVALID", await DispatchSql("SELECT platform.finish_initial_challenge($1,$2,$3,'CHALLENGE_PROOF_INVALID',0,gen_random_uuid())", tenant, failed, fence));
        var replacement = Guid.NewGuid();
        var fresh = RandomNumberGenerator.GetBytes(32);
        var provisioned = await Service().ProvisionAsync("issuer", "subject", tenant, installation, SecretDirection.Inbound, replacement, fresh, default);
        var reference = Assert.IsType<SecretReference>(provisioned.Reference);
        await using var authority = NpgsqlDataSource.Create(postgres.MigrationConnectionString);
        var confirmed = await new PendingProofKeyVerifier(authority, Store, key).ConfirmAsync(tenant, installation, reference.Id, replacement, fresh, default);
        Assert.Equal("proof_ready", confirmed.State);
        await using var admin = new NpgsqlConnection(postgres.AdminConnectionString);
        await admin.OpenAsync();
        var password = Guid.NewGuid().ToString("N");
        await PostgresFixture.ExecuteAsync(admin, $"""
            CREATE ROLE challenge_restart LOGIN PASSWORD '{password}';
            GRANT CONNECT ON DATABASE {PostgresFixture.Quote(postgres.DatabaseName)} TO challenge_restart;
            GRANT USAGE ON SCHEMA platform TO challenge_restart;
            GRANT EXECUTE ON FUNCTION platform.restart_initial_challenge(uuid,uuid,uuid,uuid,bytea,uuid) TO challenge_restart
            """);
        var file = Path.GetTempFileName();
        Guid successor;
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await File.WriteAllTextAsync(file, new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString)
            { Username = "challenge_restart", Password = password, Pooling = false }.ConnectionString);
            async Task<Guid> Restart()
            {
                var invocation = await MigratorProcess.RunAsync(null, null, discoveryWorker: true,
                    arguments: ["restart-challenge", tenant.ToString(), failed.ToString(), reference.Id.ToString(), replacement.ToString()],
                    environment: new Dictionary<string, string?>
                    {
                        ["Integrations__InstallationProtocol"] = "enabled",
                        ["ChallengeRestart__DatabaseFile"] = file,
                        ["ConnectionStrings__DiscoveryVerifier"] = null
                    });
                Assert.Equal(0, invocation.ExitCode);
                using var doc = JsonDocument.Parse(invocation.StandardOutput);
                Assert.Equal("CHALLENGE_RESTARTED", doc.RootElement.GetProperty("status").GetString());
                Assert.NotEqual(Guid.Empty, doc.RootElement.GetProperty("correlationId").GetGuid());
                return doc.RootElement.GetProperty("operationId").GetGuid();
            }
            successor = await Restart();
            Assert.Equal(successor, await Restart());
        }
        finally { File.Delete(file); }
        Assert.NotEqual(failed, successor);
        Assert.Equal(successor, await Sql("SELECT successor_operation FROM integration.challenge_remediations WHERE tenant_id=$1 AND operation_id=$2", tenant, failed));
        Assert.Equal("CHALLENGE_PROOF_INVALID", await DispatchSql("SELECT platform.finish_initial_challenge($1,$2,$3,'CHALLENGE_VERIFIED',0,gen_random_uuid())", tenant, failed, fence));
        Assert.Equal(1L, await Sql("""
            SELECT count(*) FROM integration.installation_challenges n JOIN integration.installation_challenges p
               ON n.tenant_id=p.tenant_id AND n.predecessor_operation=p.operation_id
            WHERE n.tenant_id=$1 AND n.operation_id=$2 AND n.nonce<>p.nonce AND n.challenge_id<>p.challenge_id
               AND n.status='pending' AND n.attempts=0 AND n.expires_at=n.issued_at+300 AND n.approval_revision=p.approval_revision+1
            """, tenant, successor));
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("uninstall")]
    [InlineData("disable")]
    [InlineData("revision")]
    [InlineData("grants")]
    [InlineData("key")]
    public async Task Changed_authority_while_request_is_in_flight_prevents_activation(string change)
    {
        await ApproveAsync();
        await using var workerDb = await WorkerLogin();
        await using var remote = SignedReceiver(async () =>
        {
            switch (change)
            {
                case "disable":
                    Assert.Equal("DISABLED", await Sql("SELECT platform.disable_installation($1,$2,3,'issuer','subject',$3)",tenant,installation,Guid.NewGuid().ToString()));
                    break;
                case "uninstall":
                    Assert.Equal(true, await Sql("SELECT platform.uninstall_with_revision($1,$2,3,'issuer','subject',$3)", tenant, installation, Guid.NewGuid().ToString()));
                    break;
                case "revoke":
                    Assert.Equal("PUBLISHER_REVOKED", await Sql("SELECT platform.revoke_publisher('com.example.demo','fixture',gen_random_uuid())"));
                    break;
                case "revision":
                    await Sql("UPDATE integration.installations SET revision=revision+1 WHERE tenant_id=$1 AND id=$2",tenant,installation);
                    break;
                case "grants":
                    await Sql("UPDATE integration.installations SET granted_scopes=ARRAY[]::text[] WHERE tenant_id=$1 AND id=$2",tenant,installation);
                    break;
                case "key":
                    await Sql("UPDATE integration.credential_bindings SET status='revoked' WHERE tenant_id=$1 AND operation_id=$2",tenant,operation);
                    break;
            }
        });
        await remote.StartAsync();
        var worker = new InstallationChallengeWorker(workerDb, remote.Policy());
        var result = await worker.ProcessAsync(tenant, default);
        Assert.Equal(change is "uninstall" or "disable" ? "CHALLENGE_STALE" : "CHALLENGE_BINDING_INVALID", result.Reason);
        Assert.Equal(change switch { "uninstall" => "uninstalled", "disable" => "disabled", _ => "pending_approval" }, await Sql("SELECT state FROM integration.installations WHERE tenant_id=$1 AND id=$2", tenant, installation));
        Assert.Equal(0L, await Sql("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.activated'", tenant));
    }

    [Theory]
    [InlineData("uninstall")]
    [InlineData("disable")]
    [InlineData("revoke")]
    public async Task Activation_commit_serializes_later_lifecycle_mutation(string change)
    {
        await ApproveAsync();
        await using var db = await WorkerLogin();
        await Sql("""
            CREATE FUNCTION integration.hold_activation() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF NEW.action='installation.activated' THEN PERFORM pg_advisory_xact_lock(49873); END IF; RETURN NULL; END $$;
            CREATE CONSTRAINT TRIGGER hold_activation AFTER INSERT ON audit.entries DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION integration.hold_activation()
            """);
        await using var observer = new NpgsqlConnection(postgres.AdminConnectionString);
        await observer.OpenAsync();
        await PostgresFixture.ExecuteAsync(observer, "SELECT pg_advisory_lock(49873)");
        await using var remote = SignedReceiver(() => Task.CompletedTask);
        await remote.StartAsync();
        var worker = new InstallationChallengeWorker(db, remote.Policy());
        var processing = worker.ProcessAsync(tenant, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var waiting = new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE usename='isolated_challenge' AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))", observer);
        while (await waiting.ExecuteScalarAsync(timeout.Token) is not true) await Task.Delay(25, timeout.Token);
        await using var competing = new NpgsqlConnection(postgres.AdminConnectionString);
        await competing.OpenAsync();
        await using var setting = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,false)", competing);
        setting.Parameters.AddWithValue(tenant.ToString()); await setting.ExecuteScalarAsync();
        await using var mutate = new NpgsqlCommand(change switch
        {
            "disable" => "SELECT platform.disable_installation($1,$2,3,'issuer','subject','lifecycle-race')",
            "uninstall" => "SELECT platform.uninstall_with_revision($1,$2,3,'issuer','subject','lifecycle-race')",
            _ => "SELECT platform.revoke_publisher('com.example.demo','fixture',gen_random_uuid())"
        }, competing);
        if (change != "revoke") { mutate.Parameters.AddWithValue(tenant); mutate.Parameters.AddWithValue(installation); }
        var mutation = mutate.ExecuteScalarAsync(timeout.Token);
        waiting.CommandText = "SELECT EXISTS(SELECT FROM pg_stat_activity a JOIN pg_stat_activity b ON b.pid=ANY(pg_blocking_pids(a.pid)) WHERE a.pid=$1 AND b.usename='isolated_challenge')";
        waiting.Parameters.AddWithValue(competing.ProcessID);
        while (await waiting.ExecuteScalarAsync(timeout.Token) is not true) await Task.Delay(25, timeout.Token);
        await PostgresFixture.ExecuteAsync(observer, "SELECT pg_advisory_unlock(49873)");
        Assert.Equal("INSTALLATION_ACTIVATED", (await processing).Reason);
        Assert.Equal(change switch { "uninstall" => (object)false, "disable" => "VERSION_CONFLICT", _ => "PUBLISHER_REVOKED" }, await mutation);
        Assert.Equal(1L, await Sql("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.activated'", tenant));
        if (change == "revoke")
            Assert.Equal("REVOCATION_APPLIED", await Sql("SELECT platform.reconcile_publisher_revocation($1)", tenant));
    }

    [Fact]
    public async Task Retry_after_survives_worker_restart_without_reserving_another_send()
    {
        var op=await ApproveAsync();
        await using var db=await WorkerLogin();
        await using var remote=new ManifestHttpsFixture(ctx =>
        {
            ctx.Response.StatusCode=429;
            ctx.Response.Headers.RetryAfter="120";
            return Task.CompletedTask;
        });
        await remote.StartAsync();
        Assert.Equal("CHALLENGE_RETRY_PENDING",(await new InstallationChallengeWorker(db,remote.Policy()).ProcessAsync(tenant,default)).Reason);
        Assert.Equal("CHALLENGE_IDLE",(await new InstallationChallengeWorker(db,remote.Policy()).ProcessAsync(tenant,default)).Reason);
        Assert.Equal(true,await Sql("""
            SELECT attempts=1 AND retry_at BETWEEN clock_timestamp()+interval '110 seconds' AND to_timestamp(expires_at)
            FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2
            """,tenant,op));
        Assert.Equal(1,remote.Requests);
    }

    [Fact]
    public async Task Failed_activation_audit_rolls_back_all_three_state_changes()
    {
        var op=await ApproveAsync();
        await using var db=await WorkerLogin();
        await using var remote=SignedReceiver(()=>Task.CompletedTask);
        await remote.StartAsync();
        var worker=new InstallationChallengeWorker(db,remote.Policy());
        await Sql("ALTER TABLE audit.entries ADD CONSTRAINT fixture_audit_failure CHECK(action<>'installation.activated')");
        Assert.Equal("CHALLENGE_OUTCOME_UNKNOWN",(await worker.ProcessAsync(tenant,default)).Reason);
        Assert.Equal(true,await Sql("""
            SELECT x.state='pending_approval' AND x.revision=3 AND x.active_proof_operation IS NULL
                AND j.status='pending' AND j.attempts=1 AND b.status='proof_ready'
            FROM integration.installation_challenges j JOIN integration.installations x ON (x.tenant_id,x.id)=(j.tenant_id,j.installation_id)
            JOIN integration.credential_bindings b ON (b.tenant_id,b.reference_id)=(j.tenant_id,j.credential_reference)
            WHERE j.tenant_id=$1 AND j.operation_id=$2
            """,tenant,op));
        await Sql("ALTER TABLE audit.entries DROP CONSTRAINT fixture_audit_failure");
        await Sql("UPDATE integration.installation_challenges SET lease_until=clock_timestamp() WHERE tenant_id=$1 AND operation_id=$2",tenant,op);
        Assert.Equal("INSTALLATION_ACTIVATED",(await worker.ProcessAsync(tenant,default)).Reason);
        Assert.Equal(2,remote.Requests);
    }

    [Theory]
    [InlineData("activation", "INSTALLATION_ACTIVATED")]
    [InlineData("retry", "CHALLENGE_RETRY_PENDING")]
    [InlineData("expiry", "CHALLENGE_EXPIRED")]
    [InlineData("crashedExpiry", "CHALLENGE_EXPIRED")]
    [InlineData("crashedExhaustion", "CHALLENGE_RETRIES_EXHAUSTED")]
    public async Task Lost_acknowledgement_recovers_recorded_outcome_without_another_send(string scenario, string expected)
    {
        var op = await ApproveAsync();
        var crashedReservations = scenario switch { "crashedExpiry" => 1, "crashedExhaustion" => 3, _ => 0 };
        Guid? abandonedFence = null;
        for (var i = 0; i < crashedReservations; i++)
        {
            abandonedFence = Assert.IsType<Guid>(await DispatchSql("SELECT lease FROM platform.reserve_initial_challenge($1,gen_random_uuid())", tenant));
            await Sql("UPDATE integration.installation_challenges SET lease_until=clock_timestamp() WHERE tenant_id=$1 AND operation_id=$2", tenant, op);
        }
        if (scenario is "expiry" or "crashedExpiry")
            await Sql("UPDATE integration.installation_challenges SET issued_at=0,expires_at=300 WHERE tenant_id=$1 AND operation_id=$2", tenant, op);
        await Sql("""
            CREATE FUNCTION integration.hold_activation_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF NEW.status IN ('consumed','invalidated') OR NEW.retry_at IS NOT NULL THEN PERFORM pg_advisory_xact_lock(49874); END IF; RETURN NULL; END $$;
            CREATE CONSTRAINT TRIGGER hold_activation_commit AFTER UPDATE ON integration.installation_challenges
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION integration.hold_activation_commit()
            """);
        await using var observer = new NpgsqlConnection(postgres.AdminConnectionString);
        await observer.OpenAsync();
        await PostgresFixture.ExecuteAsync(observer, "SELECT pg_advisory_lock(49874)");
        await using var gate = new PostgresReplyGate(new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString).Port);
        await using var workerDb = await WorkerLogin(gate.Port);
        await using var remote = scenario == "retry" ? new ManifestHttpsFixture(ctx =>
        {
            ctx.Response.StatusCode = 503;
            ctx.Response.Headers.RetryAfter = "40";
            return Task.CompletedTask;
        }) : SignedReceiver(() => Task.CompletedTask);
        await remote.StartAsync();
        var worker = new InstallationChallengeWorker(workerDb, remote.Policy());
        var running = worker.ProcessAsync(tenant, default);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var waiting = new NpgsqlCommand("""
            SELECT EXISTS(SELECT FROM pg_stat_activity WHERE usename='isolated_challenge'
              AND pg_backend_pid()=ANY(pg_blocking_pids(pid)) AND lower(trim(query)) LIKE 'commit%')
            """, observer);
        while (await waiting.ExecuteScalarAsync(limit.Token) is not true) await Task.Delay(25, limit.Token);
        gate.HoldReplies();
        await PostgresFixture.ExecuteAsync(observer, "SELECT pg_advisory_unlock(49874)");
        await gate.ReplyWithheld.WaitAsync(limit.Token);
        gate.Disconnect();
        var result = await running.WaitAsync(limit.Token);
        Assert.Equal(expected, result.Reason);
        Assert.Equal(op, result.OperationId);
        Assert.Equal("CHALLENGE_IDLE", (await worker.ProcessAsync(tenant, default)).Reason);
        if (scenario == "retry")
        {
            var fence = (Guid)(await Sql("SELECT fence FROM integration.challenge_attempt_commitments WHERE tenant_id=$1 AND operation_id=$2 AND attempt=1", tenant, op))!;
            await Sql("UPDATE integration.installation_challenges SET retry_at=clock_timestamp() WHERE tenant_id=$1 AND operation_id=$2", tenant, op);
            var nextFence = await DispatchSql("SELECT lease FROM platform.reserve_initial_challenge($1,gen_random_uuid())", tenant);
            Assert.NotEqual(fence, Assert.IsType<Guid>(nextFence));
            Assert.Equal(result.CorrelationId, await DispatchSql("SELECT correlation FROM platform.initial_challenge_result($1,$2,$3) WHERE reason='CHALLENGE_RETRY_PENDING'", tenant, op, fence));
        }
        if (abandonedFence is Guid stale)
        {
            Assert.Equal(result.CorrelationId, await Sql("SELECT closed_correlation FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2", tenant, op));
            Assert.Null(await DispatchSql("SELECT reason FROM platform.initial_challenge_result($1,$2,$3)", tenant, op, stale));
        }
        var sends = scenario is "activation" or "retry" ? 1 : 0;
        Assert.Equal(sends, remote.Requests);
        Assert.Equal(scenario == "retry" ? 2 : sends + crashedReservations, await Sql("SELECT attempts FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2", tenant, op));
        Assert.Equal(scenario == "activation" ? 1L : 0L, await Sql("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.activated'", tenant));

    }

    private ManifestHttpsFixture SignedReceiver(Func<Task> beforeReply, Guid? signingOperation = null, byte[]? signingKey = null) => new(async ctx =>
    {
        using var request = await JsonDocument.ParseAsync(ctx.Request.Body);
        var doc = request.RootElement;
        var fields = new[] { "tenantId", "installationId", "challengeId", "source", "keyId", "origin", "manifestHash", "nonce", "issuedAt", "expiresAt" };
        Assert.Equal(10, doc.EnumerateObject().Count());
        Assert.Equal(tenant, doc.GetProperty("tenantId").GetGuid());
        Assert.Equal(installation, doc.GetProperty("installationId").GetGuid());
        Assert.Equal((signingOperation ?? operation).ToString(), doc.GetProperty("keyId").GetString());
        Assert.Equal("https://demo.example.net", doc.GetProperty("origin").GetString());
        Assert.Equal("/modules/com.example.demo/installations/" + installation, doc.GetProperty("source").GetString());
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "../../../../../docs/contracts/demo-module.manifest.json"));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), doc.GetProperty("manifestHash").GetString());
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.InRange(now, doc.GetProperty("issuedAt").GetInt64(), doc.GetProperty("expiresAt").GetInt64() - 1);
        var frame = string.Join('\n', new[] { "crm-install-proof-v1" }.Concat(fields.Select(f => doc.GetProperty(f).ToString()))) + "\n";
        await beforeReply();
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsJsonAsync(new
        {
            challengeId = doc.GetProperty("challengeId").GetGuid(),
            proof = Convert.ToHexStringLower(HMACSHA256.HashData(signingKey ?? value, Encoding.ASCII.GetBytes(frame)))
        });
    });

    private async Task<NpgsqlDataSource> ProofConfirmationLogin()
    {
        await using var admin = new NpgsqlConnection(postgres.AdminConnectionString);
        await admin.OpenAsync();
        var password = Guid.NewGuid().ToString("N");
        await PostgresFixture.ExecuteAsync(admin, $"""
            CREATE ROLE rotation_verifier LOGIN PASSWORD '{password}';
            GRANT CONNECT ON DATABASE {PostgresFixture.Quote(postgres.DatabaseName)} TO rotation_verifier;
            GRANT USAGE ON SCHEMA platform TO rotation_verifier;
            GRANT EXECUTE ON FUNCTION platform.confirm_pending_proof_key(uuid,uuid,uuid,uuid,bytea,uuid) TO rotation_verifier;
            """);
        return NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString)
            { Username = "rotation_verifier", Password = password, Pooling = false }.ConnectionString);
    }

    private string? dispatchPassword;
    private async Task<NpgsqlDataSource> WorkerLogin(int? port = null)
    {
        await using var admin = new NpgsqlConnection(postgres.AdminConnectionString);
        await admin.OpenAsync();
        if (dispatchPassword == null)
        {
            dispatchPassword = Guid.NewGuid().ToString("N");
            await PostgresFixture.ExecuteAsync(admin, $"""
            CREATE ROLE isolated_challenge LOGIN PASSWORD '{dispatchPassword}';
            GRANT CONNECT ON DATABASE {PostgresFixture.Quote(postgres.DatabaseName)} TO isolated_challenge;
            GRANT USAGE ON SCHEMA platform TO isolated_challenge;
            GRANT EXECUTE ON FUNCTION platform.reserve_initial_challenge(uuid,uuid),platform.initial_challenge_evidence(uuid,uuid,uuid),
                platform.finish_initial_challenge(uuid,uuid,uuid,text,integer,uuid),platform.initial_challenge_result(uuid,uuid,uuid),platform.consume_initial_challenge(uuid,uuid,uuid,bytea,uuid) TO isolated_challenge
            """);
        }
        var settings = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString)
        { Username = "isolated_challenge", Password = dispatchPassword, Pooling = false };
        if (port.HasValue) { settings.Host = "127.0.0.1"; settings.Port = port.Value; }
        return NpgsqlDataSource.Create(settings.ConnectionString);
    }

    private async Task<object?> DispatchSql(string sql, params object[] values)
    {
        await using var db = await WorkerLogin();
        await using var connection = await db.OpenConnectionAsync();
        await using var scope = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,false)", connection);
        scope.Parameters.AddWithValue(tenant.ToString()); await scope.ExecuteScalarAsync();
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var val in values) cmd.Parameters.AddWithValue(val);
        return await cmd.ExecuteScalarAsync();
    }

    private string? preparerPassword;

    private async Task<ChallengeOutcome> PrepareAsync(Guid op, bool seal = false, bool separateProcess = false)
    {
        await using var admin = new NpgsqlConnection(postgres.AdminConnectionString);
        await admin.OpenAsync();
        var password = preparerPassword ?? Guid.NewGuid().ToString("N");
        if (preparerPassword == null)
            await PostgresFixture.ExecuteAsync(admin, $"""
            CREATE ROLE proof_preparer LOGIN PASSWORD '{password}';
            GRANT CONNECT ON DATABASE {PostgresFixture.Quote(postgres.DatabaseName)} TO proof_preparer;
            GRANT USAGE ON SCHEMA platform TO proof_preparer;
            GRANT EXECUTE ON FUNCTION platform.initial_challenge_preparation(uuid,uuid),
                platform.seal_initial_challenge(uuid,uuid,uuid,uuid,bytea,uuid[],bytea[]) TO proof_preparer
            """);
        await using var db = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString)
        { Username = "proof_preparer", Password = password, Pooling = false }.ConnectionString);
        preparerPassword = password;
        var reference = SecretReference.Restore((Guid)(await Sql("SELECT credential_reference FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2", tenant, op))!);
        var credentials = await ReadOnlyChallengeCredentialsAsync(reference);
        if (separateProcess)
        {
            var folder = Directory.CreateTempSubdirectory("crm-challenge-test-");
            try
            {
                string FileOf(string name, byte[] bytes)
                {
                    var file = Path.Combine(folder.FullName, name);
                    using var stream = new FileStream(file, new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        UnixCreateMode = OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite
                    });
                    stream.Write(bytes); return file;
                }
                var dbSettings = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString) { Username = "proof_preparer", Password = password, Pooling = false };
                var env = new Dictionary<string, string?>
                {
                    ["Integrations__InstallationProtocol"] = "enabled",
                    ["ChallengePrepare__BaoOrigin"] = bao.Address.ToString(),
                    ["ChallengePrepare__AppRole"] = "challenge-reader",
                    ["ChallengePrepare__DatabaseFile"] = FileOf("database", Encoding.UTF8.GetBytes(dbSettings.ConnectionString)),
                    ["ChallengePrepare__MacKeyFile"] = FileOf("mac", key),
                    ["ChallengePrepare__RoleIdFile"] = FileOf("role", Encoding.UTF8.GetBytes(credentials.RoleId)),
                    ["ChallengePrepare__WrappingTokenFile"] = FileOf("wrapper", Encoding.UTF8.GetBytes(credentials.Wrapper)),
                    ["SSL_CERT_FILE"] = FileOf("ca.pem", Encoding.ASCII.GetBytes(bao.Authority.ExportCertificatePem())),
                    ["ChallengeDispatch__DatabaseFile"] = null,
                    ["ConnectionStrings__DiscoveryVerifier"] = null
                };
                var run = await MigratorProcess.RunAsync(null, null, discoveryWorker: true, arguments: ["challenge-prepare", tenant.ToString()], environment: env);
                Assert.Equal(0, run.ExitCode);
                using var diagnostic = JsonDocument.Parse(run.StandardOutput);
                return new(diagnostic.RootElement.GetProperty("status").GetString()!, diagnostic.RootElement.GetProperty("operationId").GetGuid(),
                    diagnostic.RootElement.GetProperty("correlationId").GetGuid());
            }
            finally { folder.Delete(true); }
        }
        using var identity = new OpenBaoIdentity(bao.Address, bao.Authority, "challenge-reader", credentials.RoleId, credentials.Wrapper);
        var store = new OpenBaoSecretStore(identity, tenant, installation, SecretDirection.Inbound, NullLogger<OpenBaoSecretStore>.Instance);
        Assert.Equal(SecretStatus.Denied, (await store.CreateOwnedAsync(reference, operation, value, default)).Status);
        Assert.Equal(SecretStatus.Denied, (await store.ReadAsync(SecretReference.Create(), default)).Status);
        Assert.Equal(false, await Sql("SELECT has_function_privilege('proof_preparer','platform.consume_initial_challenge(uuid,uuid,uuid,bytea,uuid)','EXECUTE')"));
        if (seal) await bao.SealAsync();
        var prepare = new InstallationChallengePreparer(db, (t, i, d) => new OpenBaoSecretStore(identity, t, i, d, NullLogger<OpenBaoSecretStore>.Instance), key);
        return await prepare.ProcessAsync(tenant, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Healthy_approval_prepares_while_older_key_is_unavailable(bool expiredBinding)
    {
        using var signer = Key.Create(SignatureAlgorithm.Ed25519);
        var healthy = await ApproveAsync(prepare: false, anchor: signer);
        var other = Guid.NewGuid();
        await Sql("INSERT INTO integration.installations(tenant_id,id) VALUES($1,$2)", tenant, other);
        var unavailable = await ApproveAsync(prepare: false, installationId: other, anchor: signer);
        await Sql("UPDATE integration.installation_challenges SET issued_at=issued_at-10, expires_at=expires_at-10 WHERE tenant_id=$1 AND operation_id=$2", tenant, unavailable);
        if (expiredBinding)
            await Sql("UPDATE integration.credential_bindings SET expires_at=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND installation_id=$2", tenant, other);
        else
        {
            var failed = await PrepareAsync(healthy);
            Assert.Equal(unavailable, failed.OperationId);
            Assert.Equal("CHALLENGE_KEY_UNAVAILABLE", failed.Reason);
        }
        var result = await PrepareAsync(healthy);
        Assert.Equal("CHALLENGE_PREPARED", result.Reason);
        Assert.Equal(healthy, result.OperationId);
        Assert.Equal(0, await Sql("SELECT attempts FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2", tenant, unavailable));
        if (!expiredBinding)
        {
            Assert.Equal(true, await Sql("SELECT prepare_after<=to_timestamp(expires_at) FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2", tenant, unavailable));
            await Sql("UPDATE integration.installation_challenges SET prepare_after=clock_timestamp() WHERE tenant_id=$1 AND operation_id=$2", tenant, unavailable);
            var retried = await PrepareAsync(healthy);
            Assert.Equal(unavailable, retried.OperationId);
            Assert.Equal("CHALLENGE_KEY_UNAVAILABLE", retried.Reason);
        }
    }

    [Fact]
    public async Task Sealed_OpenBao_prevents_reservation_until_prepared_or_expired()
    {
        var op = await ApproveAsync(prepare: false);
        Assert.Equal("CHALLENGE_KEY_UNAVAILABLE", (await PrepareAsync(op, seal: true)).Reason);
        Assert.Null(await DispatchSql("SELECT lease FROM platform.reserve_initial_challenge($1,gen_random_uuid())", tenant));
        Assert.Equal(0, await Sql("SELECT attempts FROM integration.installation_challenges WHERE tenant_id=$1 AND operation_id=$2", tenant, op));
        await Sql("UPDATE integration.installation_challenges SET issued_at=0,expires_at=300 WHERE tenant_id=$1 AND operation_id=$2", tenant, op);
        var file=Path.GetTempFileName();
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            await File.WriteAllTextAsync(file,new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString)
                { Username="isolated_challenge",Password=dispatchPassword,Pooling=false }.ConnectionString);
            var poll=await MigratorProcess.RunAsync(null,null,discoveryWorker:true,arguments:["challenge-poll",tenant.ToString()],
                environment:new Dictionary<string,string?> { ["Integrations__InstallationProtocol"]="enabled",
                    ["ChallengeDispatch__DatabaseFile"]=file,["ChallengePrepare__DatabaseFile"]=null,["ChallengePrepare__MacKeyFile"]=null,
                    ["ChallengePrepare__WrappingTokenFile"]=null,["ConnectionStrings__DiscoveryVerifier"]=null });
            Assert.Equal(1,poll.ExitCode);
            using var result=JsonDocument.Parse(poll.StandardError);
            Assert.Equal("CHALLENGE_EXPIRED",result.RootElement.GetProperty("reasonToken").GetString());
            Assert.Equal(op,result.RootElement.GetProperty("operationId").GetGuid());
            Assert.NotEqual(Guid.Empty,result.RootElement.GetProperty("correlationId").GetGuid());
        }
        finally { File.Delete(file); }
    }

    private async Task<Guid> ApproveAsync(bool prepare = true, bool separateProcess = false, Guid? installationId = null, Key? anchor = null)
    {
        var installation = installationId ?? this.installation;
        var operation = installationId.HasValue ? Guid.NewGuid() : this.operation;
        const string origin = "https://demo.example.net", url = origin + "/manifest", module = "com.example.demo";
        await Sql("INSERT INTO integration.install_requests(tenant_id,request_key,manifest_url,installation_id,actor_issuer,actor_subject) VALUES($1,$2,$3,$4,'issuer','subject')", tenant, Guid.NewGuid(), url, installation);
        await Sql("INSERT INTO integration.discovery_work(tenant_id,installation_id) VALUES($1,$2)", tenant, installation);
        var initial = await Service().ProvisionAsync("issuer", "subject", tenant, installation, SecretDirection.Inbound, operation, value, default);
        var reference = Assert.IsType<SecretReference>(initial.Reference);
        await using var authority = NpgsqlDataSource.Create(postgres.MigrationConnectionString);
        var confirmed = await new PendingProofKeyVerifier(authority, Store, key).ConfirmAsync(tenant, installation, reference.Id, operation, value, default);
        Assert.Equal("proof_ready", confirmed.State);
        using var ownSigner = anchor == null ? Key.Create(SignatureAlgorithm.Ed25519) : null;
        var signer = anchor ?? ownSigner!;
        var publicKey = signer.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        var manifest = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "../../../../../docs/contracts/demo-module.manifest.json"));
        var sidecar = JsonSerializer.SerializeToUtf8Bytes(new { algorithm = "Ed25519", keyId = "fixture", signature = Convert.ToBase64String(SignatureAlgorithm.Ed25519.Sign(signer, manifest)) });
        await Sql("SELECT platform.enroll_publisher($1,'fixture',$2,ARRAY[$3],gen_random_uuid())", module, publicKey, origin);
        await Sql("INSERT INTO integration.manifest_snapshots(tenant_id,installation_id,manifest) VALUES($1,$2,$3)", tenant, installation, manifest);
        await Sql("""
            INSERT INTO integration.manifest_proofs(tenant_id,installation_id,manifest_hash,module_id,key_id,key_fingerprint,manifest_source,
                source_hash,sidecar,actor_issuer,actor_subject,correlation_id) VALUES($1,$2,sha256($3),$4,'fixture',sha256($5),$6,
                sha256(convert_to($6,'UTF8')),$7,'issuer','subject',gen_random_uuid())
            """, tenant, installation, manifest, module, publicKey, url, sidecar);
        await Sql("UPDATE integration.discovery_work SET status='completed',verified_origin=$3,anchor_revision=1 WHERE tenant_id=$1 AND installation_id=$2", tenant, installation, origin);
        await Sql("UPDATE integration.installations SET state='pending_approval',revision=2,candidate_hash=sha256($3) WHERE tenant_id=$1 AND id=$2", tenant, installation, manifest);
        var approval = await Sql("""
            SELECT platform.commit_install_approval($1,$2,2,'issuer','subject',sha256($3),ARRAY['demo.panel.read'],$4,$5,$3,$6,$7,'fixture',
                1,sha256($8),$9,gen_random_uuid())
            """, tenant, installation, manifest, url, origin, sidecar, module, publicKey, RandomNumberGenerator.GetBytes(32));
        Assert.StartsWith("{", Assert.IsType<string>(approval));
        var op = (Guid)(await Sql("SELECT operation_id FROM integration.installation_challenges WHERE tenant_id=$1 AND installation_id=$2", tenant, installation))!;
        if (prepare) Assert.Equal("CHALLENGE_PREPARED", (await PrepareAsync(op, separateProcess: separateProcess)).Reason);
        return op;
    }
}
