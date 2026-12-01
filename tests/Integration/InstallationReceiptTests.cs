using System.Net;
using Integration.Fixtures;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class InstallationReceiptTests() : DefinitionEndpointFixture(durableCommits: true, installationMode: "enabled")
{
    private const string Path = "/api/v1/integrations/installations";
    private const string Body = """{"manifestUrl":"https://demo.example.net:443/manifest"}""";

    [Theory]
    [InlineData("Discovery__EventNamespaces", "{\"com.example.demo\":\"demo\",\"com.example.other\":null}")]
    [InlineData("Integrations__PrivateHttpsNetworks", "https://demo.example.net 0.0.0.0/0")]
    public async Task Invalid_operator_configuration_preserves_the_discovery_budget(string setting, string invalidValue)
    {
        using var admitted = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: [Guid.NewGuid().ToString()]);
        Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
        var result = await Fixtures.MigratorProcess.RunAsync(null, null, arguments: [tenant.ToString()], discoveryWorker: true,
            environment: new Dictionary<string,string?>
            {
                ["ConnectionStrings__DiscoveryVerifier"] = db.MigrationConnectionString,
                [setting] = invalidValue,
                ["Integrations__InstallationProtocol"] = "enabled"
            });
        Assert.Equal(1, result.ExitCode);
        using var diagnostic = JsonDocument.Parse(result.StandardError);
        Assert.Equal("DISCOVERY_CONFIGURATION_INVALID", diagnostic.RootElement.GetProperty("reasonToken").GetString());
        Assert.True(Guid.TryParse(diagnostic.RootElement.GetProperty("correlationId").GetString(), out _));
        await using var dbConn = new NpgsqlConnection(db.AdminConnectionString);
        await dbConn.OpenAsync();
        await using var attempts = new NpgsqlCommand("select attempts from integration.discovery_work where tenant_id=@tenant and installation_id=@id", dbConn);
        attempts.Parameters.AddWithValue("tenant", tenant);
        attempts.Parameters.AddWithValue("id", Guid.Parse(admitted.Headers.Location!.OriginalString.Split('/')[^1]));
        Assert.Equal(0, await attempts.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("droppedHandshake", "DISCOVERY_RETRY_PENDING", "discovered")]
    [InlineData("untrustedTls", "INSTALLATION_TLS_CERTIFICATE_INVALID", "discovery_failed")]
    [InlineData("approval", "INSTALLATION_STAGED", "pending_approval")]
    [InlineData("approvalExpiresWhileLocked", "INSTALLATION_STAGED", "pending_approval")]
    [InlineData("approvalExpired", "INSTALLATION_STAGED", "pending_approval")]
    [InlineData("approvalDisable", "INSTALLATION_STAGED", "pending_approval")]
    [InlineData("approvalDisableCorruption", "INSTALLATION_STAGED", "pending_approval")]
    [InlineData("approvalDisableRevoke", "INSTALLATION_STAGED", "pending_approval")]
    [InlineData("approvalDisableUninstall", "INSTALLATION_STAGED", "pending_approval")]
    [InlineData("approvalCorruption", "INSTALLATION_STAGED", "pending_approval")]
    [InlineData("approvalRevoke", "INSTALLATION_STAGED", "pending_approval")]
    [InlineData("success", "INSTALLATION_STAGED", "pending_approval")]
    [InlineData("revoke", "PUBLISHER_TRUST_UNAVAILABLE", "discovery_failed")]
    [InlineData("outage", "DISCOVERY_RETRY_PENDING", "discovered")]
    [InlineData("missing", "INSTALLATION_FETCH_FAILED", "discovery_failed")]
    [InlineData("redirect", "INSTALLATION_REDIRECT_DENIED", "discovery_failed")]
    [InlineData("uninstall", "INSTALLATION_STALE", "uninstalled")]
    public async Task Worker_publishes_only_live_verified_https_release(string action, string outcome, string expectedState)
    {
        using var signing = NSec.Cryptography.Key.Create(NSec.Cryptography.SignatureAlgorithm.Ed25519);
        var contracts = System.IO.Path.Combine(AppContext.BaseDirectory, "../../../../../docs/contracts");
        var manifest = await File.ReadAllBytesAsync(System.IO.Path.Combine(contracts, "demo-module.manifest.json"));
        var sidecar = JsonSerializer.SerializeToUtf8Bytes(new {
            algorithm = "Ed25519", keyId = "demo", signature = Convert.ToBase64String(
                NSec.Cryptography.SignatureAlgorithm.Ed25519.Sign(signing, manifest)).TrimEnd('=').Replace('+','-').Replace('/','_')
        });
        Func<Task>? afterManifest = null;
        await using var remote = new Integration.Fixtures.ManifestHttpsFixture(async ctx =>
        {
            if (action is "outage" or "missing" or "redirect")
            {
                ctx.Response.StatusCode = action switch { "outage" => 503, "missing" => 404, _ => 307 };
                return;
            }
            if (ctx.Request.Path.Value == "/manifest.sig.json" && afterManifest != null) await afterManifest();
            var bytes = ctx.Request.Path.Value switch
            {
                "/manifest" => manifest,
                "/manifest.sig.json" => sidecar,
                var path => await File.ReadAllBytesAsync(System.IO.Path.Combine(contracts, System.IO.Path.GetFileName(path!)))
            };
            await ctx.Response.Body.WriteAsync(bytes);
        });
        await remote.StartAsync();
        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync();
        await using var enroll = new NpgsqlCommand("""
            select platform.enroll_publisher('com.example.demo','demo',@key,ARRAY['https://demo.example.net'],gen_random_uuid())
            """, admin);
        enroll.Parameters.AddWithValue("key", signing.PublicKey.Export(NSec.Cryptography.KeyBlobFormat.RawPublicKey));
        Assert.Equal("PUBLISHER_ENROLLED",await enroll.ExecuteScalarAsync());
        await using var setup = new NpgsqlCommand("""
            CREATE ROLE verifier_test NOLOGIN;
            GRANT USAGE ON SCHEMA platform TO verifier_test;
            GRANT EXECUTE ON FUNCTION platform.claim_install_discovery(uuid), platform.discovery_anchors(text),
                platform.publish_install_discovery(uuid,uuid,bigint,uuid,bytea,jsonb,text,text,bytea,bigint,text,text,bytea,uuid),
                platform.reject_install_discovery(uuid,uuid,bigint,uuid,text,uuid,boolean) TO verifier_test
            """, admin);
        await setup.ExecuteNonQueryAsync();
        using var admitted = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: [Guid.NewGuid().ToString()]);
        Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
        afterManifest = async () =>
        {
            if (action == "success")
            {
                await using var active = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE application_name='private-discovery-test' AND xact_start IS NOT NULL", admin);
                Assert.Equal(0L, await active.ExecuteScalarAsync());
            }
            if (action == "revoke")
            {
                await using var revoke = new NpgsqlCommand("select platform.revoke_publisher('com.example.demo','demo',gen_random_uuid())",admin);
                Assert.Equal("PUBLISHER_REVOKED", await revoke.ExecuteScalarAsync());
            }
            if (action == "uninstall")
            {
                using var deleted = await Send(HttpMethod.Delete, admitted.Headers.Location!.OriginalString, match: ["\"v1\""]);
                Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            }
        };
        var settings = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { ApplicationName = "private-discovery-test" };
        var builder = new NpgsqlDataSourceBuilder(settings.ConnectionString);
        builder.UsePhysicalConnectionInitializer(
            c => { using var cmd = new NpgsqlCommand("SET SESSION AUTHORIZATION verifier_test",c); cmd.ExecuteNonQuery(); },
            async c => { await using var cmd = new NpgsqlCommand("SET SESSION AUTHORIZATION verifier_test",c); await cmd.ExecuteNonQueryAsync(); });
        await using var data = builder.Build();
        // EOF during the handshake before the peer delivers a certificate.
        var policy = action == "droppedHandshake"
            ? new Platform.Infrastructure.Integrations.EndpointPolicy((_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),
                (_, _) => ValueTask.FromResult<Stream>(new MemoryStream()))
            : remote.Policy(useSystemTrust: action == "untrustedTls", privateOrigin: action is "success" or "redirect");
        var worker = new Platform.Infrastructure.Integrations.DiscoveryWorker(data, policy,
            new Dictionary<string,string> { ["com.example.demo"] = "demo" });
        var correlation = Guid.NewGuid();
        Assert.Equal(outcome, await worker.ProcessAsync(tenant, default, correlation));
        using var detail = await Send(HttpMethod.Get, admitted.Headers.Location!.OriginalString);
        using var representation = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        Assert.Equal(expectedState, representation.RootElement.GetProperty("state").GetString());
        if (action.StartsWith("approval", StringComparison.Ordinal))
        {
            var path = admitted.Headers.Location!.OriginalString;
            var installation = Guid.Parse(path.Split('/')[^1]);
            await ExerciseApprovalAsync(admin, path, installation, representation.RootElement.GetProperty("manifestHash").GetString()!,
                action);
        }
        if (action == "untrustedTls")
        {
            Assert.Equal(outcome, representation.RootElement.GetProperty("reasonToken").GetString());
            Assert.Equal(correlation, representation.RootElement.GetProperty("correlationId").GetGuid());
            Assert.Equal("DISCOVERY_IDLE", await worker.ProcessAsync(tenant, default));
            Assert.Equal(1, remote.Dials);
            Assert.Equal(0, remote.Requests);
            await using var attempts = new NpgsqlCommand("select attempts from integration.discovery_work where tenant_id=@tenant and installation_id=@id", admin);
            attempts.Parameters.AddWithValue("tenant", tenant);
            attempts.Parameters.AddWithValue("id", Guid.Parse(admitted.Headers.Location!.OriginalString.Split('/')[^1]));
            Assert.Equal(1, await attempts.ExecuteScalarAsync());
            return;
        }
        if (action == "droppedHandshake") Assert.Equal(0, remote.Requests);
        else if (action is "outage" or "missing" or "redirect") Assert.Equal(1, remote.Dials);
        else Assert.True(remote.Dials > 2);
    }

    private async Task ExerciseApprovalAsync(NpgsqlConnection admin, string path, Guid installation, string hash, string scenario)
    {
        var password = Guid.NewGuid().ToString("N");
        const string read = "platform.approval_evidence(uuid,uuid,bigint,text,text)";
        const string finish = "platform.commit_install_approval(uuid,uuid,bigint,text,text,bytea,text[],text,text,bytea,bytea,text,text,bigint,bytea,bytea,uuid)";
        await PostgresFixture.ExecuteAsync(admin, $"""
            CREATE ROLE approval_verifier LOGIN PASSWORD '{password}';
            GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO approval_verifier;
            GRANT USAGE ON SCHEMA platform TO approval_verifier;
            GRANT EXECUTE ON FUNCTION {read}, {finish}, platform.request_installation_reapproval(uuid,uuid,bigint,text,text,text),
                platform.reapproval_result(uuid,uuid,text,text) TO approval_verifier;
            """);
        await using var access = new NpgsqlCommand("SELECT has_function_privilege($1,$2,'EXECUTE')", admin);
        access.Parameters.AddWithValue(db.ApplicationRole);
        access.Parameters.AddWithValue(finish);
        Assert.Equal(false, await access.ExecuteScalarAsync());

        var operation = Guid.NewGuid();
        await using var seed = new NpgsqlCommand("""
            SELECT set_config('crm.tenant_id',@tenant::text,false);
            SELECT * FROM platform.secret_intent(@tenant,@id,'inbound',@op,sha256('fixture'::bytea),@iss,'owner',gen_random_uuid());
            SELECT platform.confirm_pending_proof_key(@tenant,@id,b.reference_id,@op,b.payload_mac,gen_random_uuid())
                FROM integration.credential_bindings b WHERE b.tenant_id=@tenant AND b.operation_id=@op
            """, admin);
        seed.Parameters.AddWithValue("tenant", tenant); seed.Parameters.AddWithValue("id", installation);
        seed.Parameters.AddWithValue("op", operation); seed.Parameters.AddWithValue("iss", Issuer);
        await seed.ExecuteNonQueryAsync();
        var body = JsonSerializer.Serialize(new { manifestHash = hash, grantedScopes = new[] { "demo.panel.read" } });
        var target = path + "/approvals";
        Task<HttpResponseMessage> Approve(string payload, string match = "\"v2\"") =>
            Send(HttpMethod.Post, target, payload, match: [match]);
        using (var fenced = await Approve(body)) await Problem(fenced, HttpStatusCode.ServiceUnavailable, "PUBLISHER_TRUST_UNAVAILABLE");
        var login = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = "approval_verifier", Password = password };
        await RestartApiAsync("enabled", login.ConnectionString);
        using (var unrelated = await Send(HttpMethod.Get, path)) Assert.Equal(HttpStatusCode.MethodNotAllowed, unrelated.StatusCode);
        using (var anonymous = await Send(HttpMethod.Post, target, body, anonymous: true)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using (var agent = await Send(HttpMethod.Post, target, body, subject: "agent", match: ["\"v2\""]))
            await Problem(agent, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
        using (var foreign = await Send(HttpMethod.Post, target, body, subject: "other", selected: other.ToString(), match: ["\"v2\""]))
            await Problem(foreign, HttpStatusCode.NotFound, "NOT_FOUND");
        using (var spoof = await Approve(JsonSerializer.Serialize(new { manifestHash=hash, grantedScopes=Array.Empty<string>(), tenantId=other })))
            await Problem(spoof, HttpStatusCode.BadRequest, "REQUEST_INVALID");
        using (var denied = await Approve(body.Replace("demo.panel.read", "other.read")))
            await Problem(denied, HttpStatusCode.Conflict, "INSTALLATION_SCOPE_DENIED");
        await using var revoke = new NpgsqlCommand("SELECT platform.revoke_publisher('com.example.demo','demo',gen_random_uuid())", admin);
        if (scenario == "approvalExpired")
        {
            await using var expire = new NpgsqlCommand("UPDATE integration.credential_bindings SET expires_at=now()-interval '1 second' WHERE operation_id=$1", admin);
            expire.Parameters.AddWithValue(operation);
            Assert.Equal(1, await expire.ExecuteNonQueryAsync());
            using var rejected = await Approve(body);
            await Problem(rejected, HttpStatusCode.ServiceUnavailable, "INSTALLATION_PROOF_KEY_UNAVAILABLE");
        }
        else if (scenario == "approvalExpiresWhileLocked")
        {
            await using var expiry = new NpgsqlCommand("""
                UPDATE integration.credential_bindings SET expires_at=clock_timestamp()+interval '5 seconds' WHERE operation_id=$1
                """, admin);
            expiry.Parameters.AddWithValue(operation);
            Assert.Equal(1, await expiry.ExecuteNonQueryAsync());
            await using var tx = await admin.BeginTransactionAsync();
            await using var hold = new NpgsqlCommand("SELECT reference_id FROM integration.credential_bindings WHERE operation_id=$1 FOR UPDATE", admin, tx);
            hold.Parameters.AddWithValue(operation);
            Assert.IsType<Guid>(await hold.ExecuteScalarAsync());
            var approving = Approve(body);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var blocked = new NpgsqlCommand("""
                SELECT EXISTS(SELECT FROM pg_stat_activity WHERE usename='approval_verifier' AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))
                    AND (SELECT expires_at<=clock_timestamp() FROM integration.credential_bindings WHERE operation_id=$1)
                """, admin, tx);
            blocked.Parameters.AddWithValue(operation);
            while (await blocked.ExecuteScalarAsync(timeout.Token) is not true) await Task.Delay(25, timeout.Token);
            await tx.CommitAsync();
            using var rejected = await approving;
            await Problem(rejected, HttpStatusCode.ServiceUnavailable, "INSTALLATION_PROOF_KEY_UNAVAILABLE");
        }
        else if (scenario.StartsWith("approvalDisable", StringComparison.Ordinal))
        {
            // Import a historical expired binding beside the live one, as after a restore.
            await using var import = new NpgsqlCommand("""
                INSERT INTO integration.credential_bindings(tenant_id,installation_id,direction,key_id,status,operation_id,
                    payload_mac,proof_confirmed_at,proof_confirmation_id,proof_confirmed_by,proof_storage_version,expires_at)
                SELECT tenant_id,installation_id,direction,'expired-import',status,gen_random_uuid(),payload_mac,
                    proof_confirmed_at,gen_random_uuid(),proof_confirmed_by,proof_storage_version,now()-interval '1 day'
                FROM integration.credential_bindings WHERE operation_id=$1
                """, admin);
            import.Parameters.AddWithValue(operation);
            Assert.Equal(1, await import.ExecuteNonQueryAsync());
            using var approved = await Approve(body);
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
            await RestartApiAsync("enabled");
            using (var spoofed = await Send(HttpMethod.Patch, path, """{"state":"disabled","tenantId":"spoof"}""", match: ["\"v3\""]))
                await Problem(spoofed, HttpStatusCode.BadRequest, "REQUEST_INVALID");
            using var disabled = await Send(HttpMethod.Patch, path, """{"state":"disabled"}""", match: ["\"v3\""]);
            Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
            Assert.Equal("\"v4\"", disabled.Headers.ETag!.Tag);
            using var result = JsonDocument.Parse(await disabled.Content.ReadAsStringAsync());
            Assert.Equal("disabled", result.RootElement.GetProperty("state").GetString());
            await using var state = new NpgsqlCommand("""
                SELECT c.credential_operation=$2 AND c.status='invalidated' AND b.status='revoked' AND EXISTS(
                    SELECT FROM audit.entries WHERE target_id=c.installation_id AND action='installation.disabled')
                FROM integration.installation_challenges c JOIN integration.credential_bindings b
                    ON (b.tenant_id,b.reference_id)=(c.tenant_id,c.credential_reference) WHERE c.installation_id=$1
                """, admin);
            state.Parameters.AddWithValue(installation);
            state.Parameters.AddWithValue(operation);
            Assert.Equal(true, await state.ExecuteScalarAsync());
            using var stale = await Send(HttpMethod.Patch, path, """{"state":"disabled"}""", match: ["\"v3\""]);
            await Problem(stale, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
            using var repeated = await Send(HttpMethod.Patch, path, """{"state":"disabled"}""", match: ["\"v4\""]);
            Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
            Assert.Equal("\"v4\"", repeated.Headers.ETag!.Tag);
            const string reopenBody = """{"state":"active"}""";
            using (var fallback = await Send(HttpMethod.Patch, path, reopenBody, match: ["\"v4\""]))
                await Problem(fallback, HttpStatusCode.ServiceUnavailable, "PUBLISHER_TRUST_UNAVAILABLE");
            await RestartApiAsync("enabled", login.ConnectionString);
            using (var routedDisable = await Send(HttpMethod.Patch, path, """{"state":"disabled"}""", match: ["\"v4\""]))
            {
                Assert.Equal(HttpStatusCode.OK, routedDisable.StatusCode);
                Assert.Equal("\"v4\"", routedDisable.Headers.ETag!.Tag);
            }
            if (scenario == "approvalDisableCorruption")
            {
                await using var damage = new NpgsqlCommand("UPDATE integration.manifest_proofs SET sidecar=$1 WHERE tenant_id=$2 AND installation_id=$3", admin);
                damage.Parameters.AddWithValue("{}"u8.ToArray());
                damage.Parameters.AddWithValue(tenant);
                damage.Parameters.AddWithValue(installation);
                Assert.Equal(1, await damage.ExecuteNonQueryAsync());
                await using var appLogin = new NpgsqlConnection(db.ApplicationConnectionString);
                await appLogin.OpenAsync();
                await using var tenantContext = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,false)", appLogin);
                tenantContext.Parameters.AddWithValue(tenant.ToString());
                await tenantContext.ExecuteNonQueryAsync();
                await using var gated = new NpgsqlCommand("SELECT platform.request_installation_reapproval($1,$2,4,$3,'owner','acl-check')", appLogin);
                gated.Parameters.AddWithValue(tenant);
                gated.Parameters.AddWithValue(installation);
                gated.Parameters.AddWithValue(Issuer);
                var denied = await Assert.ThrowsAsync<PostgresException>(() => gated.ExecuteScalarAsync());
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
                using var invalid = await Send(HttpMethod.Patch, path, reopenBody, match: ["\"v4\""]);
                await Problem(invalid, HttpStatusCode.ServiceUnavailable, "PUBLISHER_TRUST_UNAVAILABLE");
                await RestartApiAsync("enabled");
                using var retained = await Send(HttpMethod.Get, path);
                Assert.Equal("\"v4\"", retained.Headers.ETag!.Tag);
                await using var retainedAudit = new NpgsqlCommand("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.reapproval_requested'", admin);
                retainedAudit.Parameters.AddWithValue(tenant);
                retainedAudit.Parameters.AddWithValue(installation);
                Assert.Equal(0L, await retainedAudit.ExecuteScalarAsync());
                return;
            }
            if (scenario != "approvalDisable")
            {
                await using var tx = await admin.BeginTransactionAsync();
                if (scenario == "approvalDisableRevoke")
                {
                    revoke.Transaction = tx;
                    Assert.Equal("PUBLISHER_REVOKED", await revoke.ExecuteScalarAsync());
                }
                else
                {
                    await using var uninstall = new NpgsqlCommand("SELECT platform.uninstall_with_revision($1,$2,4,$3,'owner','uninstall')", admin, tx);
                    uninstall.Parameters.AddWithValue(tenant);
                    uninstall.Parameters.AddWithValue(installation);
                    uninstall.Parameters.AddWithValue(Issuer);
                    Assert.Equal(true, await uninstall.ExecuteScalarAsync());
                }
                var opening = Send(HttpMethod.Patch, path, reopenBody, match: ["\"v4\""]);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await using var blocked = new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE usename IN ($1,'approval_verifier') AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))", admin, tx);
                blocked.Parameters.AddWithValue(db.ApplicationRole);
                await using var refresh = new NpgsqlCommand("SELECT pg_stat_clear_snapshot()", admin, tx);
                while (await blocked.ExecuteScalarAsync(timeout.Token) is not true)
                {
                    await refresh.ExecuteNonQueryAsync(timeout.Token);
                    await Task.Delay(25, timeout.Token);
                }
                await tx.CommitAsync();
                using var rejected = await opening;
                if (scenario == "approvalDisableRevoke")
                    await Problem(rejected, HttpStatusCode.ServiceUnavailable, "PUBLISHER_TRUST_UNAVAILABLE");
                else
                {
                    await Problem(rejected, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
                    using var terminal = await Send(HttpMethod.Patch, path, reopenBody, match: ["\"v5\""]);
                    await Problem(terminal, HttpStatusCode.Conflict, "INSTALLATION_STATE_INVALID");
                }
                return;
            }
            using (var missing = await Send(HttpMethod.Patch, path, reopenBody))
                await Problem(missing, HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED");
            using (var old = await Send(HttpMethod.Patch, path, reopenBody, match: ["\"v3\""]))
                await Problem(old, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
            using (var deniedPatch = await Send(HttpMethod.Patch, path, reopenBody, subject: "agent", match: ["\"v4\""]))
                await Problem(deniedPatch, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
            using (var foreignPatch = await Send(HttpMethod.Patch, path, reopenBody, subject: "other", selected: other.ToString(), match: ["\"v4\""]))
                await Problem(foreignPatch, HttpStatusCode.NotFound, "NOT_FOUND");
            using var activate = await Send(HttpMethod.Patch, path, """{"state":"active"}""", match: ["\"v4\""]);
            Assert.Equal(HttpStatusCode.OK, activate.StatusCode);
            Assert.Equal("\"v5\"", activate.Headers.ETag!.Tag);
            using var reopened = JsonDocument.Parse(await activate.Content.ReadAsStringAsync());
            Assert.Equal("pending_approval", reopened.RootElement.GetProperty("state").GetString());
            Assert.Empty(reopened.RootElement.GetProperty("grantedScopes").EnumerateArray());
            using (var replay = await Send(HttpMethod.Patch, path, reopenBody, match: ["\"v5\""]))
            {
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                Assert.Equal("\"v5\"", replay.Headers.ETag!.Tag);
            }
            await RestartApiAsync("enabled", login.ConnectionString);
            using (var noFreshKey = await Approve(body, "\"v5\""))
                await Problem(noFreshKey, HttpStatusCode.ServiceUnavailable, "INSTALLATION_PROOF_KEY_UNAVAILABLE");
            seed.Parameters["op"].Value = Guid.NewGuid();
            await seed.ExecuteNonQueryAsync();
            using var freshApproval = await Approve(body, "\"v5\"");
            Assert.Equal(HttpStatusCode.OK, freshApproval.StatusCode);
            Assert.Equal("\"v6\"", freshApproval.Headers.ETag!.Tag);
            using var approvedAgain = JsonDocument.Parse(await freshApproval.Content.ReadAsStringAsync());
            Assert.Equal("pending_approval", approvedAgain.RootElement.GetProperty("state").GetString());
            return;
        }
        else if (scenario == "approvalRevoke")
        {
            await using var tx = await admin.BeginTransactionAsync();
            revoke.Transaction = tx;
            Assert.Equal("PUBLISHER_REVOKED", await revoke.ExecuteScalarAsync());
            var approving = Approve(body);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var blocked = new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE usename='approval_verifier' AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))", admin, tx);
            while (await blocked.ExecuteScalarAsync(timeout.Token) is not true) await Task.Delay(25, timeout.Token);
            await tx.CommitAsync();
            using var rejected = await approving;
            await Problem(rejected, HttpStatusCode.ServiceUnavailable, "PUBLISHER_TRUST_UNAVAILABLE");
        }
        else if (scenario == "approvalCorruption")
        {
            byte[][] corruptSidecars =
            [
                "{}"u8.ToArray(),
                """{"algorithm":"Ed25519","keyId":"\uD800","signature":"invalid"}"""u8.ToArray()
            ];
            foreach (var sidecar in corruptSidecars)
            {
                await using var corrupt = new NpgsqlCommand("UPDATE integration.manifest_proofs SET sidecar=$1 WHERE tenant_id=$2 AND installation_id=$3", admin);
                corrupt.Parameters.AddWithValue(sidecar);
                corrupt.Parameters.AddWithValue(tenant);
                corrupt.Parameters.AddWithValue(installation);
                Assert.Equal(1, await corrupt.ExecuteNonQueryAsync());
                using var rejected = await Approve(body);
                await Problem(rejected, HttpStatusCode.ServiceUnavailable, "PUBLISHER_TRUST_UNAVAILABLE");
            }
        }
        else
        {
            await PostgresFixture.ExecuteAsync(admin, "ALTER TABLE audit.entries ADD CONSTRAINT approval_audit_outage CHECK(action<>'installation.approved')");
            using (var rejected = await Approve(body)) await Problem(rejected, HttpStatusCode.ServiceUnavailable, "INSTALL_REQUEST_UNAVAILABLE");
            await PostgresFixture.ExecuteAsync(admin, """
                ALTER TABLE audit.entries DROP CONSTRAINT approval_audit_outage;
                CREATE FUNCTION integration.hold_approval_commit() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN PERFORM pg_advisory_xact_lock(54321); RETURN NULL; END $$;
                CREATE CONSTRAINT TRIGGER hold_approval_commit AFTER INSERT ON integration.installation_challenges
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION integration.hold_approval_commit();
                SELECT pg_advisory_lock(54321);
                """);
            var approving = Approve(body);
            await using var revoker = new NpgsqlConnection(db.AdminConnectionString);
            await revoker.OpenAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var blocked = new NpgsqlCommand("SELECT EXISTS(SELECT FROM pg_stat_activity WHERE usename='approval_verifier' AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))", admin);
            while (await blocked.ExecuteScalarAsync(timeout.Token) is not true) await Task.Delay(25, timeout.Token);
            await using var concurrentRevoke = new NpgsqlCommand(revoke.CommandText, revoker);
            var revoking = concurrentRevoke.ExecuteScalarAsync(timeout.Token);
            blocked.CommandText = """
                SELECT EXISTS(SELECT FROM pg_stat_activity a JOIN pg_stat_activity b ON b.pid=ANY(pg_blocking_pids(a.pid))
                    WHERE b.usename='approval_verifier' AND a.pid=$1)
                """;
            blocked.Parameters.AddWithValue(revoker.ProcessID);
            while (await blocked.ExecuteScalarAsync(timeout.Token) is not true) await Task.Delay(25, timeout.Token);
            await PostgresFixture.ExecuteAsync(admin, "SELECT pg_advisory_unlock(54321)");
            using var result = await approving;
            Assert.Equal("PUBLISHER_REVOKED", await revoking);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Equal("\"v3\"", result.Headers.ETag!.Tag);
            using var responseBody = JsonDocument.Parse(await result.Content.ReadAsStringAsync());
            Assert.Equal("pending_approval", responseBody.RootElement.GetProperty("state").GetString());
            Assert.Equal("demo.panel.read", responseBody.RootElement.GetProperty("grantedScopes")[0].GetString());
            using var replay = await Approve(body);
            await Problem(replay, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
            using var repeat = await Approve(body, "\"v3\"");
            await Problem(repeat, HttpStatusCode.Conflict, "INSTALLATION_STATE_INVALID");
            await ExerciseReconciliationAsync(admin, installation);
        }
        await using var count = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.approved'),
                (SELECT count(*) FROM integration.installation_challenges WHERE tenant_id=$1 AND installation_id=$2 AND attempts=0
                    AND expires_at-issued_at=300 AND octet_length(nonce)=32 AND credential_operation=$3),
                (SELECT count(*) FROM integration.credential_bindings WHERE tenant_id=$1 AND installation_id=$2 AND status='active')
            """, admin);
        count.Parameters.AddWithValue(tenant); count.Parameters.AddWithValue(installation); count.Parameters.AddWithValue(operation);
        await using var row = await count.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync()); Assert.Equal(scenario == "approval" ? 1 : 0, row.GetInt64(0));
        Assert.Equal(scenario == "approval" ? 1 : 0, row.GetInt64(1)); Assert.Equal(0, row.GetInt64(2));
    }

    private async Task ExerciseReconciliationAsync(NpgsqlConnection admin, Guid installation)
    {
        var reconcilePassword = Guid.NewGuid().ToString("N");
        await PostgresFixture.ExecuteAsync(admin, $"""
            CREATE ROLE revocation_reconciler LOGIN PASSWORD '{reconcilePassword}';
            GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO revocation_reconciler;
            GRANT USAGE ON SCHEMA platform TO revocation_reconciler;
            GRANT EXECUTE ON FUNCTION platform.reconcile_publisher_revocation(uuid) TO revocation_reconciler;
            """);
        var reconcileLogin = new NpgsqlConnectionStringBuilder(db.AdminConnectionString)
            { Username="revocation_reconciler", Password=reconcilePassword, Pooling=false };
        async Task<string> Reconcile(Guid selected)
        {
            await using var session = new NpgsqlConnection(reconcileLogin.ConnectionString);
            await session.OpenAsync();
            await using var scope = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,false)",session);
            scope.Parameters.AddWithValue(tenant.ToString()); await scope.ExecuteScalarAsync();
            await using var run = new NpgsqlCommand("SELECT platform.reconcile_publisher_revocation($1)",session);
            run.Parameters.AddWithValue(selected);
            return (string)(await run.ExecuteScalarAsync())!;
        }
        Assert.Equal("REVOCATION_TENANT_INVALID", await Reconcile(other));
        await using (var hold = await admin.BeginTransactionAsync())
        {
            await using var lockRow = new NpgsqlCommand("SELECT FROM integration.installations WHERE tenant_id=$1 AND id=$2 FOR UPDATE",admin,hold);
            lockRow.Parameters.AddWithValue(tenant); lockRow.Parameters.AddWithValue(installation);
            await lockRow.ExecuteNonQueryAsync();
            var both = Task.WhenAll(Reconcile(tenant),Reconcile(tenant));
            await using var observer = new NpgsqlConnection(db.AdminConnectionString);
            await observer.OpenAsync();
            await using var waiting = new NpgsqlCommand("""
                SELECT count(*) FROM pg_stat_activity WHERE usename='revocation_reconciler' AND cardinality(pg_blocking_pids(pid))>0
                """,observer);
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while ((long)(await waiting.ExecuteScalarAsync(wait.Token))! != 2) await Task.Delay(25,wait.Token);
            await hold.CommitAsync();
            var outcomes = await both;
            Assert.Contains("REVOCATION_APPLIED",outcomes);
            Assert.Contains("REVOCATION_RETRY",outcomes);
        }
        Assert.Equal("REVOCATION_IDLE",await Reconcile(tenant));
        var config = System.IO.Path.GetTempFileName();
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(config, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await File.WriteAllTextAsync(config,reconcileLogin.ConnectionString);
            var poll = await Fixtures.MigratorProcess.RunAsync(null,null,discoveryWorker:true,
                arguments:["reconcile-revocation",tenant.ToString()],environment:new Dictionary<string,string?>
                {
                    ["Revocation__DatabaseFile"]=config,
                    ["ConnectionStrings__DiscoveryVerifier"]=null,
                    ["Integrations__InstallationProtocol"]=null
                });
            Assert.Equal(0,poll.ExitCode);
            using var diagnostic = JsonDocument.Parse(poll.StandardOutput);
            Assert.Equal("REVOCATION_IDLE",diagnostic.RootElement.GetProperty("status").GetString());
            Assert.True(Guid.TryParse(diagnostic.RootElement.GetProperty("correlationId").GetString(),out _));
        }
        finally { File.Delete(config); }
        await using var closed = new NpgsqlCommand("""
            SELECT count(*) FROM integration.installations x JOIN integration.installation_challenges c
                ON (c.tenant_id,c.installation_id)=(x.tenant_id,x.id)
            JOIN integration.credential_bindings b ON (b.tenant_id,b.reference_id)=(c.tenant_id,c.credential_reference)
            JOIN audit.entries a ON (a.tenant_id,a.target_id)=(x.tenant_id,x.id)
            WHERE x.tenant_id=$1 AND x.id=$2 AND x.state='disabled' AND x.revision=4
              AND c.status='invalidated' AND b.status='revoked' AND a.action='installation.publisher_revoked' AND a.actor_subject='revocation_reconciler'
            """, admin);
        closed.Parameters.AddWithValue(tenant);
        closed.Parameters.AddWithValue(installation);
        Assert.Equal(1L, await closed.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discovery_closes_abandoned_attempts_after_restart(bool expireDeadline)
    {
        using var admitted = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: [Guid.NewGuid().ToString()]);
        Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
        for (var n = 0; n <= (expireDeadline ? 1 : 5); n++)
        {
            await using var conn = new NpgsqlConnection(db.MigrationConnectionString);
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using var scope = new NpgsqlCommand("select set_config('crm.tenant_id',@tenant,true)",conn,tx);
            scope.Parameters.AddWithValue("tenant", tenant.ToString());
            await scope.ExecuteNonQueryAsync();
            if (n > 0)
            {
                await using var clock = new NpgsqlCommand("""
                    update integration.discovery_work set lease_until=clock_timestamp()-interval '1 second',
                      deadline=case when @expired then clock_timestamp()-interval '1 second' else deadline end
                    where tenant_id=@tenant
                    """,conn,tx);
                clock.Parameters.AddWithValue("expired",expireDeadline);
                clock.Parameters.AddWithValue("tenant",tenant);
                await clock.ExecuteNonQueryAsync();
            }
            await using var claim = new NpgsqlCommand("select lease_id from platform.claim_install_discovery(@tenant)",conn,tx);
            claim.Parameters.AddWithValue("tenant",tenant);
            var lease = await claim.ExecuteScalarAsync();
            if (n == (expireDeadline ? 1 : 5)) Assert.Null(lease);
            else Assert.IsType<Guid>(lease);
            await tx.CommitAsync();
        }
        using var detail = await Send(HttpMethod.Get,admitted.Headers.Location!.OriginalString);
        using var doc = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        Assert.Equal("DISCOVERY_RETRIES_EXHAUSTED",doc.RootElement.GetProperty("reasonToken").GetString());
        Assert.Equal("\"v2\"",detail.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task Concurrent_claims_reserve_once_and_a_replaced_lease_cannot_fail_the_request()
    {
        using var admitted = await Send(HttpMethod.Post,Path,Body,idempotencyKeys: [Guid.NewGuid().ToString()]);
        Assert.Equal(HttpStatusCode.Accepted,admitted.StatusCode);
        var id = Guid.Parse(admitted.Headers.Location!.OriginalString.Split('/')[^1]);
        async Task<object?> Run(string sql, Guid? lease = null)
        {
            await using var conn = new NpgsqlConnection(db.MigrationConnectionString);
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using var scope = new NpgsqlCommand("select set_config('crm.tenant_id',@tenant,true)",conn,tx);
            scope.Parameters.AddWithValue("tenant",tenant.ToString());
            await scope.ExecuteNonQueryAsync();
            await using var cmd = new NpgsqlCommand(sql,conn,tx);
            cmd.Parameters.AddWithValue("tenant",tenant);
            cmd.Parameters.AddWithValue("id",id);
            if (lease.HasValue) cmd.Parameters.AddWithValue("lease",lease.Value);
            var result = await cmd.ExecuteScalarAsync();
            await tx.CommitAsync();
            return result;
        }
        const string claim = "select lease_id from platform.claim_install_discovery(@tenant)";
        var first = Assert.IsType<Guid>(Assert.Single((await Task.WhenAll(Enumerable.Range(0,8).Select(_ => Run(claim)))).OfType<Guid>()));
        await Run("update integration.discovery_work set lease_until=clock_timestamp()-interval '1 second' where tenant_id=@tenant and installation_id=@id");
        var replacement = Assert.IsType<Guid>(await Run(claim));
        Assert.NotEqual(first,replacement);
        const string reject = "select platform.reject_install_discovery(@tenant,@id,1,@lease,'MANIFEST_SIGNATURE_INVALID',gen_random_uuid(),false)";
        Assert.Equal("INSTALLATION_STALE",await Run(reject,first));
        Assert.Equal("MANIFEST_SIGNATURE_INVALID",await Run(reject,replacement));
        Assert.Equal(2,await Run("select attempts from integration.discovery_work where tenant_id=@tenant and installation_id=@id"));
    }

    [Fact]
    public async Task Discovery_claim_reserves_one_attempt_and_preserves_exact_source()
    {
        using var admitted = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: [Guid.NewGuid().ToString()]);
        Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
        await using var conn = new NpgsqlConnection(db.MigrationConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var context = new NpgsqlCommand("select set_config('crm.tenant_id', @tenant, true)", conn, tx);
        context.Parameters.AddWithValue("tenant", tenant.ToString());
        await context.ExecuteNonQueryAsync();
        await using var claim = new NpgsqlCommand("select manifest_url from platform.claim_install_discovery(@tenant)", conn, tx);
        claim.Parameters.AddWithValue("tenant", tenant);
        Assert.Equal("https://demo.example.net:443/manifest", await claim.ExecuteScalarAsync());
        Assert.Null(await claim.ExecuteScalarAsync());
        await tx.CommitAsync();
    }

    [Fact]
    public async Task Admission_requires_authorized_tenant_and_exact_idempotent_request()
    {
        string[] key = [Guid.NewGuid().ToString()];
        using var missing = await Send(HttpMethod.Post, Path, Body);
        await Problem(missing, HttpStatusCode.BadRequest, "INSTALL_REQUEST_KEY_INVALID");
        using var denied = await Send(HttpMethod.Post, Path, Body, subject: "agent", idempotencyKeys: key);
        await Problem(denied, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
        using var anonymous = await Send(HttpMethod.Post, Path, Body, anonymous: true, idempotencyKeys: key);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Send(HttpMethod.Post, Path, Body, idempotencyKeys: key)));
        try
        {
            foreach (var response in concurrent)
            {
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal(2, doc.RootElement.EnumerateObject().Count());
                Assert.Equal("discovered", doc.RootElement.GetProperty("state").GetString());
                Assert.Equal(Path + "/" + doc.RootElement.GetProperty("id").GetGuid(), response.Headers.Location!.OriginalString);
                Assert.Equal(concurrent[0].Headers.Location, response.Headers.Location);
            }
            using var conflict = await Send(HttpMethod.Post, Path, Body.Replace(":443", ""), idempotencyKeys: key);
            await Problem(conflict, HttpStatusCode.Conflict, "INSTALL_REQUEST_CONFLICT");
            using var foreign = await Send(HttpMethod.Post, Path, Body, subject: "other", selected: other.ToString(), idempotencyKeys: key);
            Assert.Equal(HttpStatusCode.Accepted, foreign.StatusCode);
            Assert.NotEqual(concurrent[0].Headers.Location, foreign.Headers.Location);
            Assert.Equal(1, await Count("integration.discovery_work", tenant));
        }
        finally { foreach (var response in concurrent) response.Dispose(); }
    }

    [Fact]
    public async Task Pending_receipt_has_conditional_tenant_reads_and_repeatable_tombstone()
    {
        string[] key = [Guid.NewGuid().ToString()];
        using var admitted = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
        var path = admitted.Headers.Location!.OriginalString;
        using var get = await Send(HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal("\"v1\"", get.Headers.ETag!.Tag);
        using var foreign = await Send(HttpMethod.Get, path, subject: "other", selected: other.ToString());
        await Problem(foreign, HttpStatusCode.NotFound, "NOT_FOUND");
        foreach (var method in new[] { HttpMethod.Patch, HttpMethod.Delete, HttpMethod.Post })
        {
            var target = method == HttpMethod.Post ? path + "/approvals" : path;
            using var missing = await Send(method, target);
            await Problem(missing, (HttpStatusCode)428, "PRECONDITION_REQUIRED");
            using var invalid = await Send(method, target, match: ["*"]);
            await Problem(invalid, HttpStatusCode.BadRequest, "PRECONDITION_INVALID");
            using var stale = await Send(method, target, match: ["\"v2\""]);
            await Problem(stale, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
            if (method != HttpMethod.Delete)
            {
                using var ineligible = await Send(method, target, match: ["\"v1\""]);
                await Problem(ineligible, HttpStatusCode.Conflict, "INSTALLATION_STATE_INVALID");
            }
        }
        using var deleted = await Send(HttpMethod.Delete, path, match: ["\"v1\""]);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var repeated = await Send(HttpMethod.Delete, path, match: ["\"v2\""]);
        Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);
        using var tombstone = await Send(HttpMethod.Get, path);
        Assert.Equal("\"v2\"", tombstone.Headers.ETag!.Tag);
        using var item = JsonDocument.Parse(await tombstone.Content.ReadAsStringAsync());
        Assert.Equal("uninstalled", item.RootElement.GetProperty("state").GetString());
        Assert.Equal(2, item.RootElement.EnumerateObject().Count());
        using var page = await Send(HttpMethod.Get, Path);
        using var list = JsonDocument.Parse(await page.Content.ReadAsStringAsync());
        Assert.Equal(item.RootElement.ToString(), list.RootElement.GetProperty("items")[0].ToString());
        using var replay = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
        Assert.Equal(await admitted.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Discovery_failure_and_uninstall_fence_each_other_on_the_installation_revision()
    {
        foreach (bool deleteFirst in new[] { true, false })
        {
            using var admitted = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: [Guid.NewGuid().ToString()]);
            var path = admitted.Headers.Location!.OriginalString;
            var id = Guid.Parse(path.Split('/')[^1]);
            if (deleteFirst)
            {
                using var deletion = await Send(HttpMethod.Delete, path, match: ["\"v1\""]);
                Assert.Equal(HttpStatusCode.NoContent, deletion.StatusCode);
            }
            await using var dbConnection = new NpgsqlConnection(db.MigrationConnectionString);
            await dbConnection.OpenAsync();
            await using var tx = await dbConnection.BeginTransactionAsync();
            await using var setting = new NpgsqlCommand("SELECT set_config('crm.tenant_id',@t,true)", dbConnection, tx);
            setting.Parameters.AddWithValue("t", tenant.ToString());
            await setting.ExecuteNonQueryAsync();
            await using var finish = new NpgsqlCommand("SELECT platform.fail_install_discovery(@t,@i,1,'MANIFEST_SIGNATURE_INVALID','test-correlation')", dbConnection, tx);
            finish.Parameters.AddWithValue("t", tenant);
            finish.Parameters.AddWithValue("i", id);
            Assert.Equal(!deleteFirst, await finish.ExecuteScalarAsync());
            await tx.CommitAsync();
            using var detail = await Send(HttpMethod.Get, path);
            Assert.Equal("\"v2\"", detail.Headers.ETag!.Tag);
            using var item = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            Assert.Equal(deleteFirst ? "uninstalled" : "discovery_failed", item.RootElement.GetProperty("state").GetString());
            if (!deleteFirst)
            {
                Assert.Equal("test-correlation", item.RootElement.GetProperty("correlationId").GetString());
                using var stale = await Send(HttpMethod.Delete, path, match: ["\"v1\""]);
                await Problem(stale, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
                using var deletion = await Send(HttpMethod.Delete, path, match: ["\"v2\""]);
                Assert.Equal(HttpStatusCode.NoContent, deletion.StatusCode);
            }
        }
    }

    [Fact]
    public async Task Commit_failure_returns_retryable_problem_and_retains_no_partial_acknowledgement()
    {
        const string inject = """
            CREATE FUNCTION integration.reject_test_commit() RETURNS trigger LANGUAGE plpgsql AS $f$
                BEGIN RAISE EXCEPTION 'test'; END $f$;
            CREATE CONSTRAINT TRIGGER reject_test_commit AFTER INSERT ON integration.discovery_work
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION integration.reject_test_commit();
            """;
        await using var connection = new NpgsqlConnection(db.MigrationConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(inject, connection);
        await command.ExecuteNonQueryAsync();
        string[] key = [Guid.NewGuid().ToString()];
        using var failed = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
        await Problem(failed, HttpStatusCode.ServiceUnavailable, "INSTALL_REQUEST_UNAVAILABLE");
        Assert.Null(failed.Headers.Location);
        foreach (var table in new[] { "integration.installations", "integration.discovery_work", "integration.install_requests" })
            Assert.Equal(0, await Count(table, tenant));
        command.CommandText = "DROP TRIGGER reject_test_commit ON integration.discovery_work";
        await command.ExecuteNonQueryAsync();
        using var replay = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
    }

    [Fact]
    public async Task Materialization_preserves_receipt_and_metadata_through_stale_delete_and_tombstone()
    {
        string[] key = [Guid.NewGuid().ToString()];
        using var admitted = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
        var path = admitted.Headers.Location!.OriginalString;
        var id = Guid.Parse(path.Split('/')[^1]);
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        await using var tx = await owner.BeginTransactionAsync();
        await using var context = new NpgsqlCommand("SELECT set_config('crm.tenant_id',@t,true)", owner, tx);
        context.Parameters.AddWithValue("t", tenant.ToString());
        await context.ExecuteNonQueryAsync();
        // The verifier-only database boundary accepts its caller's verified evidence.
        // Cryptographic verification has its own tests outside this transaction.
        await using var stage = new NpgsqlCommand("""
            SELECT platform.finish_install_discovery(@t,@i,1,
                convert_to('{"moduleId":"demo.module","version":"1.0.0","permissions":["read"]}','UTF8'),'[]'::jsonb,
                'demo.module','public-test',sha256('test'::bytea),@source,convert_to('{"keyId":"public-test"}','UTF8'),gen_random_uuid())
            """, owner, tx);
        stage.Parameters.AddWithValue("t", tenant);
        stage.Parameters.AddWithValue("i", id);
        stage.Parameters.AddWithValue("source", "https://demo.example.net/manifest");
        Assert.Equal("INSTALLATION_SOURCE_INVALID", await stage.ExecuteScalarAsync());
        stage.Parameters["source"].Value = "https://demo.example.net:443/manifest";
        Assert.Equal("INSTALLATION_STAGED", await stage.ExecuteScalarAsync());
        var deleting = Send(HttpMethod.Delete, path, match: ["\"v1\""]);
        await tx.CommitAsync();
        using var stale = await deleting;
        await Problem(stale, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
        using var pending = await Send(HttpMethod.Get, path);
        Assert.Equal("\"v2\"", pending.Headers.ETag!.Tag);
        using var remove = await Send(HttpMethod.Delete, path, match: ["\"v2\""]);
        Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);
        using var tombstone = await Send(HttpMethod.Get, path);
        Assert.Equal("\"v3\"", tombstone.Headers.ETag!.Tag);
        using var metadata = JsonDocument.Parse(await tombstone.Content.ReadAsStringAsync());
        Assert.Equal("uninstalled", metadata.RootElement.GetProperty("state").GetString());
        Assert.Equal("demo.module", metadata.RootElement.GetProperty("moduleId").GetString());
        Assert.Equal(8, metadata.RootElement.EnumerateObject().Count());
        using var replay = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
        Assert.Equal(await admitted.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Lost_commit_acknowledgement_replays_original_receipt()
    {
        // The private Testcontainer has no standby. Only the admission transaction
        // waits for synchronous replication after its local commit record is durable.
        await using var admin = new NpgsqlConnection(db.AdminConnectionString);
        await admin.OpenAsync();
        await using var control = new NpgsqlCommand("SET synchronous_commit=off", admin);
        await control.ExecuteNonQueryAsync();
        var app = Integration.Fixtures.PostgresFixture.Quote(db.ApplicationRole);
        control.CommandText = $"ALTER ROLE {app} SET synchronous_commit=off";
        await control.ExecuteNonQueryAsync();
        control.CommandText = """
            CREATE FUNCTION integration.wait_for_receipt_ack() RETURNS trigger LANGUAGE plpgsql AS $f$
                BEGIN PERFORM set_config('synchronous_commit','on',true); RETURN NEW; END $f$;
            CREATE TRIGGER wait_for_receipt_ack AFTER INSERT ON integration.discovery_work
                FOR EACH ROW EXECUTE FUNCTION integration.wait_for_receipt_ack()
            """;
        await control.ExecuteNonQueryAsync();
        control.CommandText = "ALTER SYSTEM SET synchronous_standby_names='receipt_test_standby'";
        await control.ExecuteNonQueryAsync();
        control.CommandText = "SELECT pg_reload_conf()";
        await control.ExecuteScalarAsync();
        try
        {
            string[] key = [Guid.NewGuid().ToString()];
            var posting = Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            control.CommandText = """
                SELECT pg_terminate_backend(pid) FROM pg_stat_activity
                WHERE usename=@app AND wait_event='SyncRep' AND datname=current_database()
                """;
            control.Parameters.AddWithValue("app", db.ApplicationRole);
            while (await control.ExecuteScalarAsync(timeout.Token) is not true)
                await Task.Delay(25, timeout.Token);
            using var unknown = await posting;
            await Problem(unknown, HttpStatusCode.ServiceUnavailable, "INSTALL_REQUEST_UNAVAILABLE");
            Assert.Null(unknown.Headers.Location);
            control.CommandText = "SELECT installation_id FROM integration.install_requests WHERE tenant_id=@t AND request_key=@k";
            control.Parameters.AddWithValue("t", tenant);
            control.Parameters.AddWithValue("k", Guid.Parse(key[0]));
            var committedId = Assert.IsType<Guid>(await control.ExecuteScalarAsync());
            await RestartApiAsync("enabled");
            using var replay = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
            Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
            Assert.Equal(Path + "/" + committedId, replay.Headers.Location!.OriginalString);
            Assert.Equal(1, await Count("integration.discovery_work", tenant));
            using var get = await Send(HttpMethod.Get, replay.Headers.Location!.OriginalString);
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        }
        finally
        {
            control.CommandText = "ALTER SYSTEM RESET synchronous_standby_names";
            await control.ExecuteNonQueryAsync();
            control.CommandText = "SELECT pg_reload_conf()";
            await control.ExecuteScalarAsync();
        }
    }

    [Fact]
    public async Task Read_only_rollback_retains_issued_locations_across_restart()
    {
        string[] key = [Guid.NewGuid().ToString()];
        using var admitted = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
        var location = admitted.Headers.Location!.OriginalString;
        await RestartApiAsync("read-only");
        using var fenced = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: [Guid.NewGuid().ToString()]);
        await Problem(fenced, HttpStatusCode.ServiceUnavailable, "INSTALL_REQUEST_UNAVAILABLE");
        using var read = await Send(HttpMethod.Get, location);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal("\"v1\"", read.Headers.ETag!.Tag);
        await RestartApiAsync("enabled");
        using var replay = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
        Assert.Equal(admitted.Headers.Location, replay.Headers.Location);
    }

    [Fact]
    public async Task Public_receipt_fences_legacy_staging_and_credential_activation()
    {
        using var admitted = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: [Guid.NewGuid().ToString()]);
        var id = Guid.Parse(admitted.Headers.Location!.OriginalString.Split('/')[^1]);
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        await using var tx = await owner.BeginTransactionAsync();
        await using var sql = new NpgsqlCommand("SELECT set_config('crm.tenant_id',@selector,true)", owner, tx);
        sql.Parameters.AddWithValue("selector", tenant.ToString());
        sql.Parameters.AddWithValue("t", tenant);
        sql.Parameters.AddWithValue("i", id);
        sql.Parameters.AddWithValue("iss", Issuer);
        await sql.ExecuteNonQueryAsync();
        sql.CommandText = "SELECT platform.can_stage_manifest(@t,@i,@iss,'owner')";
        Assert.Equal(false, await sql.ExecuteScalarAsync());
        sql.CommandText = "SELECT platform.create_secret_binding(@t,@i,'inbound','test-key',@iss,'owner',gen_random_uuid())";
        Assert.IsType<Guid>(await sql.ExecuteScalarAsync());
        sql.CommandText = "UPDATE integration.credential_bindings SET status='active' WHERE tenant_id=@t AND installation_id=@i";
        var rejected = await Assert.ThrowsAsync<PostgresException>(() => sql.ExecuteNonQueryAsync());
        Assert.Equal("INSTALLATION_PROOF_REQUIRED", rejected.MessageText);
    }

    [Fact]
    public async Task Historical_unclassified_installation_cannot_be_uninstalled()
    {
        var id = Guid.NewGuid();
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        await using var seed = new NpgsqlCommand("""
            SELECT set_config('crm.tenant_id',@selector,false);
            INSERT INTO integration.installations(tenant_id,id) VALUES(@t,@i);
            INSERT INTO integration.credential_bindings(tenant_id,installation_id,direction,key_id) VALUES(@t,@i,'inbound','historical');
            """, owner);
        seed.Parameters.AddWithValue("selector", tenant.ToString());
        seed.Parameters.AddWithValue("t", tenant);
        seed.Parameters.AddWithValue("i", id);
        await seed.ExecuteNonQueryAsync();
        using var stale = await Send(HttpMethod.Delete, Path + "/" + id, match: ["\"v2\""]);
        await Problem(stale, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
        using var deletion = await Send(HttpMethod.Delete, Path + "/" + id, match: ["\"v1\""]);
        await Problem(deletion, HttpStatusCode.ServiceUnavailable, "INSTALL_REQUEST_UNAVAILABLE");
        seed.CommandText = """
            SELECT i.state='discovered' AND i.revision=1 AND b.status='pending'
                AND NOT EXISTS(SELECT FROM integration.installation_uninstalls u WHERE u.tenant_id=@t AND u.installation_id=@i)
            FROM integration.installations i JOIN integration.credential_bindings b ON (b.tenant_id,b.installation_id)=(i.tenant_id,i.id)
            WHERE i.tenant_id=@t AND i.id=@i
            """;
        Assert.Equal(true, await seed.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_manifest_url_encoding_is_a_client_error(bool invalidUtf8)
    {
        byte[] bytes = invalidUtf8
            ? [.. """{"manifestUrl":"https://demo.example.net/"""u8.ToArray(), 0xff, (byte)'"', (byte)'}']
            : """{"manifestUrl":"https://demo.example.net/\uD800"}"""u8.ToArray();
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/json");
        using var response = await Send(HttpMethod.Post, Path, chunkedBody: content, idempotencyKeys: [Guid.NewGuid().ToString()]);
        await Problem(response, HttpStatusCode.BadRequest, "REQUEST_INVALID");
        Assert.Equal(0, await Count("integration.install_requests", tenant));
    }

    [Fact]
    public async Task Historical_snapshot_with_unrepresentable_metadata_fails_closed()
    {
        var id = Guid.NewGuid();
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        await using var seed = new NpgsqlCommand("""
            SELECT set_config('crm.tenant_id',@selector,false);
            INSERT INTO integration.installations(tenant_id,id) VALUES(@t,@i);
            INSERT INTO integration.manifest_snapshots(tenant_id,installation_id,manifest) VALUES(@t,@i,@bytes);
            UPDATE integration.installations SET state='pending_approval',candidate_hash=sha256(@bytes)
                WHERE tenant_id=@t AND id=@i;
            """, owner);
        seed.Parameters.AddWithValue("selector", tenant.ToString());
        seed.Parameters.AddWithValue("t", tenant);
        seed.Parameters.AddWithValue("i", id);
        seed.Parameters.AddWithValue("bytes", """{"moduleId":"demo.module","version":"1.0.0"}"""u8.ToArray());
        await seed.ExecuteNonQueryAsync();
        foreach (var state in new[] { "pending_approval", "uninstalled" })
        {
            seed.CommandText = "UPDATE integration.installations SET state=@state WHERE tenant_id=@t AND id=@i";
            if (!seed.Parameters.Contains("state")) seed.Parameters.AddWithValue("state", state);
            else seed.Parameters["state"].Value = state;
            await seed.ExecuteNonQueryAsync();
            foreach (var path in new[] { Path + "/" + id, Path })
            {
                using var read = await Send(HttpMethod.Get, path);
                await Problem(read, HttpStatusCode.ServiceUnavailable, "INSTALL_REQUEST_UNAVAILABLE");
            }
            using var deletion = await Send(HttpMethod.Delete, Path + "/" + id, match: ["\"v1\""]);
            await Problem(deletion, HttpStatusCode.ServiceUnavailable, "INSTALL_REQUEST_UNAVAILABLE");
        }
    }
}
