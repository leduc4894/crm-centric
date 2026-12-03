using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.JsonWebTokens;
using NSec.Cryptography;
using System.Security.Cryptography;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Integration.Fixtures;
using Microsoft.IdentityModel.Tokens;
using Platform.Infrastructure.Secrets;
using Platform.Infrastructure.Integrations;
using Npgsql;
using Xunit;

namespace Integration;

public sealed partial class InstallationChallengeWorkerTests
{
    [Fact]
    public async Task Keycloak_client_credentials_bind_exact_scope_audience_issuer_and_client()
    {
        const string clientId = "panel-registration", audience = "independent-panel", scope = "demo.panel.read";
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var successorSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var bootstrapPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var realm = JsonSerializer.SerializeToUtf8Bytes(new
        {
            realm = "outbound",
            enabled = true,
            defaultDefaultClientScopes = Array.Empty<string>(),
            defaultOptionalClientScopes = Array.Empty<string>(),
            clientScopes = new[] { new { name = scope, protocol = "openid-connect",
                attributes = new Dictionary<string,string> { ["include.in.token.scope"] = "true" } } },
            clients = new[] { (clientId, secret), ("panel-successor", successorSecret) }.Select(pair => new
            {
                clientId = pair.Item1,
                secret = pair.Item2,
                publicClient = false,
                enabled = true,
                protocol = "openid-connect",
                serviceAccountsEnabled = true,
                standardFlowEnabled = false,
                directAccessGrantsEnabled = false,
                fullScopeAllowed = false,
                defaultClientScopes = Array.Empty<string>(),
                optionalClientScopes = new[] { scope },
                protocolMappers = new[] { new { name = "receiver", protocol = "openid-connect",
                    protocolMapper = "oidc-audience-mapper", config = new Dictionary<string,string>
                    { ["included.custom.audience"] = audience, ["access.token.claim"] = "true" } } }
            }).ToArray()
        });
        var builder = new ContainerBuilder(ContainerImages.Pins["KEYCLOAK_IMAGE"])
            .WithPortBinding(8080, true)
            .WithEnvironment("KC_HOSTNAME", "https://issuer.example.net")
            .WithResourceMapping(realm, "/opt/keycloak/data/import/outbound-realm.json")
            .WithResourceMapping(Encoding.UTF8.GetBytes(bootstrapPassword), "/tmp/test-admin-password")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", "test-retirement-admin")
            .WithEntrypoint("/bin/sh", "-c")
            .WithCommand("export KC_BOOTSTRAP_ADMIN_PASSWORD=$(cat /tmp/test-admin-password); exec /opt/keycloak/bin/kc.sh start-dev --import-realm")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080)
                .ForPath("/realms/outbound/.well-known/openid-configuration")));
        if (Environment.GetEnvironmentVariable("CI_RESOURCE_OWNER") is { } owner)
            builder = builder.WithLabel("io.crm-centric.ci-owner", owner);
        await using var keycloak = builder.Build();
        await keycloak.StartAsync();
        await ContainerImages.CaptureImageEvidence(keycloak.Id, secret, successorSecret, bootstrapPassword);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var loopback = $"http://{keycloak.Hostname}:{keycloak.GetMappedPublicPort(8080)}/realms/outbound";
        using var grant = await http.PostAsync(loopback + "/protocol/openid-connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = clientId,
                ["client_secret"] = secret,
                ["scope"] = scope
            }));
        Assert.True(grant.IsSuccessStatusCode);
        using var payload = await grant.Content.ReadFromJsonAsync<JsonDocument>();
        var token = payload!.RootElement.GetProperty("access_token").GetString()!;
        var keys = new JsonWebKeySet(await http.GetStringAsync(loopback + "/protocol/openid-connect/certs")).GetSigningKeys();
        const string issuer = "https://issuer.example.net/realms/outbound";
        Assert.NotNull(await OutboundAccessToken.VerifiedExpiryAsync(token, keys, issuer, clientId, audience, [scope]));
        Assert.Null(await OutboundAccessToken.VerifiedExpiryAsync(token, keys, issuer, clientId, "another", [scope]));
        Assert.Null(await OutboundAccessToken.VerifiedExpiryAsync(token, keys, issuer, "another", audience, [scope]));
        Assert.Null(await OutboundAccessToken.VerifiedExpiryAsync(token, keys, issuer + "/another", clientId, audience, [scope]));
        Assert.Null(await OutboundAccessToken.VerifiedExpiryAsync(token, keys, issuer, clientId, audience, ["admin"]));

        var operation = Guid.NewGuid();
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var expiry = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds();
        using var signingKey = Key.Create(SignatureAlgorithm.Ed25519);
        var registration = new OutboundProofAttempt(tenant, installation, operation, 1, "panel", issuer, clientId,
            audience, [scope], ManifestHttpsFixture.Source, signingKey.PublicKey.Export(KeyBlobFormat.RawPublicKey), nonce, expiry);
        var issuerLeaks=0;
        var receiverLeaks=0;
        long authenticatedTokenExpiry=0;
        await using var issuerServer = new ManifestHttpsFixture(async context =>
        {
            if (context.Request.Headers.ContainsKey("Authorization") || context.Request.Path == "/.well-known/crm-outbound-credential/v1")
            { Interlocked.Increment(ref issuerLeaks); context.Response.StatusCode=400; return; }
            if (context.Request.Path.Value!.StartsWith("/realms/outbound/", StringComparison.Ordinal))
            {
                var path = context.Request.Path.Value["/realms/outbound".Length..];
                using var forward = new HttpRequestMessage(new HttpMethod(context.Request.Method), loopback + path);
                if (context.Request.Method == "POST")
                {
                    forward.Content = new StreamContent(context.Request.Body);
                    forward.Content.Headers.ContentType = new("application/x-www-form-urlencoded");
                }
                using var result = await http.SendAsync(forward);
                context.Response.StatusCode = (int)result.StatusCode;
                context.Response.ContentType = "application/json";
                await result.Content.CopyToAsync(context.Response.Body);
                return;
            }
            context.Response.StatusCode=404;
        }, "issuer.example.net");
        await issuerServer.StartAsync();
        await using var receiver = new ManifestHttpsFixture(async context =>
        {
            if (context.Request.HasFormContentType || context.Request.Path.Value!.Contains("/protocol/",StringComparison.Ordinal))
            { Interlocked.Increment(ref receiverLeaks); context.Response.StatusCode=400; return; }
            if (context.Request.Path != "/.well-known/crm-outbound-credential/v1") { context.Response.StatusCode = 404; return; }
            var authorization = context.Request.Headers.Authorization.ToString();
            if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal)) { context.Response.StatusCode = 401; return; }
            var bearer = authorization[7..];
            var identity = await new JsonWebTokenHandler().ValidateTokenAsync(bearer, new TokenValidationParameters
            {
                ValidIssuer = issuer,
                ValidAudience = audience,
                IssuerSigningKeys = keys,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                ClockSkew = TimeSpan.Zero,
                LogValidationExceptions = false
            });
            if (!identity.IsValid || identity.SecurityToken is not JsonWebToken verified
                || verified.GetClaim("azp").Value is not (clientId or "panel-successor") || verified.GetClaim("scope").Value != scope)
            { context.Response.StatusCode = 403; return; }
            var registeredClient = verified.GetClaim("azp").Value;
            long enrolledRevision = registeredClient == clientId ? 1 : 2;
            var request = (await JsonNode.ParseAsync(context.Request.Body))!.AsObject();
            if (request.ContainsKey("client_secret") || request.ContainsKey("grant_type"))
            { Interlocked.Increment(ref receiverLeaks); context.Response.StatusCode=400; return; }
            if (request.Count != 5 || (int)request["version"]! != 1 || (long)request["enrollmentRevision"]! != enrolledRevision
                || (long)request["expiresAt"]! <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            { context.Response.StatusCode = 400; return; }
            Interlocked.Exchange(ref authenticatedTokenExpiry,verified.GetPayloadValue<long>("exp"));
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(bearer)));
            var unsigned = new JsonObject
            {
                ["version"] = 1,
                ["operationId"] = request["operationId"]!.DeepClone(),
                ["tenantId"] = tenant.ToString(),
                ["installationId"] = installation.ToString(),
                ["enrollmentRevision"] = enrolledRevision,
                ["purpose"] = "panel",
                ["issuer"] = issuer,
                ["clientId"] = registeredClient,
                ["audience"] = audience,
                ["scopes"] = new JsonArray(scope),
                ["nonce"] = request["nonce"]!.DeepClone(),
                ["tokenSha256"] = digest,
                ["expiresAt"] = request["expiresAt"]!.DeepClone()
            };
            var lines = new[] {"crm-outbound-receipt-v1",(string)unsigned["operationId"]!,tenant.ToString(),installation.ToString(),
                ((long)unsigned["enrollmentRevision"]!).ToString(),"panel",issuer,registeredClient,audience,scope,(string)unsigned["nonce"]!,
                digest,((long)unsigned["expiresAt"]!).ToString(),""};
            unsigned["signature"] = Base64UrlEncoder.Encode(SignatureAlgorithm.Ed25519.Sign(signingKey, Encoding.ASCII.GetBytes(string.Join('\n', lines))));
            await context.Response.WriteAsJsonAsync(unsigned);
        });
        await receiver.StartAsync();
        var network = receiver.PolicyWith(issuerServer);
        var probe = new OutboundCredentialProbe(network);
        Assert.Equal("OUTBOUND_PROOF_VERIFIED", (await probe.VerifyAsync(registration, Encoding.UTF8.GetBytes(secret), default)).Reason);
        Assert.Equal("OUTBOUND_RECEIPT_INVALID", (await probe.VerifyAsync(registration with { Tenant = Guid.NewGuid() }, Encoding.UTF8.GetBytes(secret), default)).Reason);

        await ApproveAsync();
        await using var onboarding = SignedReceiver(() => Task.CompletedTask);
        await onboarding.StartAsync();
        await using var dispatch = await WorkerLogin();
        Assert.Equal("INSTALLATION_ACTIVATED", (await new InstallationChallengeWorker(dispatch, onboarding.Policy(privateOrigin: true))
            .ProcessAsync(tenant, default)).Reason);
        await AllowOutboundStorageAsync(tenant, installation);
        var trustedIssuer = Guid.NewGuid();
        await Sql("INSERT INTO integration.outbound_issuers(id,issuer) VALUES($1,$2)", trustedIssuer, issuer);
        var lifecycle = new SecretLifecycle(database, Store, Service());
        var provisionSettings = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString)
        {
            Username = "outbound_staging",
            Password = Guid.NewGuid().ToString("N"),
            Pooling = false
        };
        await using var administrator = new NpgsqlConnection(postgres.AdminConnectionString);
        await administrator.OpenAsync();
        await PostgresFixture.ExecuteAsync(administrator, $"""
            CREATE ROLE outbound_staging LOGIN PASSWORD '{provisionSettings.Password}';
            GRANT CONNECT ON DATABASE {PostgresFixture.Quote(postgres.DatabaseName)} TO outbound_staging;
            GRANT USAGE ON SCHEMA platform TO outbound_staging;
            GRANT EXECUTE ON FUNCTION platform.operator_outbound_intent(uuid,uuid,uuid,bytea,uuid) TO outbound_staging;
            """);
        await Sql("""
            INSERT INTO integration.outbound_operator_scopes(login_oid,login_name,tenant_id,installation_id,purpose,issuer_id,staff_issuer,staff_subject)
            VALUES('outbound_staging'::regrole::oid,'outbound_staging',$1,$2,'panel',$3,'issuer','subject')
            """, tenant, installation, trustedIssuer);
        await using var provisioningDb = NpgsqlDataSource.Create(provisionSettings.ConnectionString);
        var provisioner = new OperatorProvisioning(provisioningDb, Store, key);
        var successor = Guid.NewGuid();
        async Task Enroll(Guid id, string client, long rev) => await Sql("""
            INSERT INTO integration.outbound_registrations(id,tenant_id,installation_id,purpose,issuer_id,client_id,audience,scopes,receiver_key,revision)
            VALUES($1,$2,$3,'panel',$4,$5,$6,ARRAY[$7],$8,$9)
            """, id, tenant, installation, trustedIssuer, client, audience, scope, registration.ReceiverKey, rev);
        await Enroll(operation, clientId, 1);
        var first = await provisioner.RunAsync(tenant, installation, operation, Encoding.UTF8.GetBytes(secret), true, default, SecretDirection.Outbound);
        Assert.Equal("OUTBOUND_PROOF_REQUIRED", first.State);
        var login = await OutboundProofLoginAsync();
        await using var verifierDb = NpgsqlDataSource.Create(login.ConnectionString);
        var verifier = new OutboundProofVerifier(verifierDb, network, Store, key);
        await Sql("""
            CREATE FUNCTION integration.hold_outbound_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF NEW.verified_at IS NOT NULL THEN PERFORM pg_advisory_xact_lock(972616); END IF; RETURN NULL; END $$;
            CREATE CONSTRAINT TRIGGER hold_outbound_commit AFTER UPDATE ON integration.outbound_proofs
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION integration.hold_outbound_commit()
            """);
        await using var observer = new NpgsqlConnection(postgres.AdminConnectionString);
        await observer.OpenAsync();
        await PostgresFixture.ExecuteAsync(observer, "SELECT pg_advisory_lock(972616)");
        await using var gate = new PostgresReplyGate(login.Port);
        var gated = new NpgsqlConnectionStringBuilder(login.ConnectionString) { Host = "127.0.0.1", Port = gate.Port };
        await using var gatedDb = NpgsqlDataSource.Create(gated.ConnectionString);
        var unknown = new OutboundProofVerifier(gatedDb, network, Store, key).VerifyAsync(tenant, installation, operation, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await using var waiting = new NpgsqlCommand("""
            SELECT EXISTS(SELECT FROM pg_stat_activity WHERE usename=$1 AND pg_backend_pid()=ANY(pg_blocking_pids(pid))
                AND lower(trim(query)) LIKE 'commit%')
            """, observer);
        waiting.Parameters.AddWithValue(login.Username!);
        while (await waiting.ExecuteScalarAsync(timeout.Token) is not true) await Task.Delay(25, timeout.Token);
        gate.HoldReplies();
        await PostgresFixture.ExecuteAsync(observer, "SELECT pg_advisory_unlock(972616)");
        await gate.ReplyWithheld.WaitAsync(timeout.Token);
        gate.Disconnect();
        Assert.Equal("OUTBOUND_ACTIVATION_RECORDED", (await unknown.WaitAsync(timeout.Token)).Reason);
        Assert.Equal(1L, await Sql("SELECT count(*) FROM integration.outbound_proofs WHERE tenant_id=$1 AND registration_id=$2 AND verified_at IS NOT NULL", tenant, operation));
        Assert.Equal("OUTBOUND_ACTIVATION_RECORDED", (await verifier.VerifyAsync(tenant, installation, operation, default)).Reason);
        Assert.Equal(authenticatedTokenExpiry,await Sql("SELECT observed_token_exp FROM integration.outbound_proofs WHERE tenant_id=$1 AND registration_id=$2 AND verified_at IS NOT NULL",tenant,operation));

        await Enroll(successor, "panel-successor", 2);
        var second = await provisioner.RunAsync(tenant, installation, successor, Encoding.UTF8.GetBytes(successorSecret), true, default, SecretDirection.Outbound);
        Assert.Equal("OUTBOUND_PROOF_REQUIRED", second.State);
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => verifier.VerifyAsync(tenant, installation, successor, default)));
        Assert.Single(concurrent, r => r.Reason == "OUTBOUND_CREDENTIAL_ACTIVATED");
        Assert.Equal("OUTBOUND_ACTIVATION_INELIGIBLE", (await verifier.VerifyAsync(tenant, installation, operation, default)).Reason);
        Assert.Equal(operation, await Sql("SELECT retired_registration_id FROM integration.outbound_proofs WHERE tenant_id=$1 AND registration_id=$2 AND verified_at IS NOT NULL", tenant, successor));
        var priorStage = await provisioner.RunAsync(tenant, installation, successor,
            Encoding.UTF8.GetBytes(successorSecret), false, default, SecretDirection.Outbound);
        Assert.Equal("active", priorStage.State);
        await Sql("UPDATE integration.outbound_issuers SET enabled=false WHERE id=$1", trustedIssuer);
        await Sql("UPDATE integration.outbound_issuers SET enabled=true WHERE id=$1", trustedIssuer);
        Assert.Equal("OUTBOUND_ACTIVATION_INELIGIBLE", (await verifier.VerifyAsync(tenant, installation, successor, default)).Reason);
        var staleStage = await provisioner.RunAsync(tenant, installation, successor,
            Encoding.UTF8.GetBytes(successorSecret), false, default, SecretDirection.Outbound);
        Assert.Equal("CREDENTIAL_INELIGIBLE", staleStage.Reason);
        Assert.Equal("revoked", (await lifecycle.RevokeAsync("issuer", "subject", tenant, installation, second.Reference!.Value, default)).State);
        Assert.Equal("OUTBOUND_ACTIVATION_INELIGIBLE", (await verifier.VerifyAsync(tenant, installation, successor, default)).Reason);

        Assert.Equal(2L, await Sql("""
            SELECT count(*) FROM integration.outbound_retirements
              WHERE tenant_id=$1 AND installation_id=$2 AND attested_at IS NULL
            """, tenant, installation));

        var origin = loopback[..loopback.IndexOf("/realms/", StringComparison.Ordinal)];
        using var adminGrant = await http.PostAsync(origin + "/realms/master/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "admin-cli",
                ["username"] = "test-retirement-admin",
                ["password"] = bootstrapPassword
            }));
        Assert.True(adminGrant.IsSuccessStatusCode);
        using var adminToken = await adminGrant.Content.ReadFromJsonAsync<JsonDocument>();
        using var issuerAdmin = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        issuerAdmin.DefaultRequestHeaders.Authorization = new("Bearer", adminToken!.RootElement.GetProperty("access_token").GetString());
        var endpoint = origin + "/admin/realms/outbound/clients";
        var clients = await issuerAdmin.GetFromJsonAsync<JsonElement>(endpoint + "?clientId=" + clientId);
        var client = clients.EnumerateArray().Single();
        var clientEndpoint = endpoint + "/" + client.GetProperty("id").GetString();
        using var disable = await issuerAdmin.PutAsJsonAsync(clientEndpoint, new { enabled = false });
        Assert.True(disable.IsSuccessStatusCode);
        var readBack = await issuerAdmin.GetFromJsonAsync<JsonElement>(clientEndpoint);
        Assert.Equal(clientId, readBack.GetProperty("clientId").GetString());
        Assert.False(readBack.GetProperty("enabled").GetBoolean());
        using var denied = await http.PostAsync(loopback + "/protocol/openid-connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = secret,
            ["scope"] = scope
        }));
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized,denied.StatusCode);
        using var deniedBody=await denied.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal("invalid_client",deniedBody!.RootElement.GetProperty("error").GetString());
        Assert.NotNull(await OutboundAccessToken.VerifiedExpiryAsync(token, keys, issuer, clientId, audience, [scope]));
        var retireSettings = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString) { Username = "outbound_retirement", Password = Guid.NewGuid().ToString("N"), Pooling = false };
        await PostgresFixture.ExecuteAsync(administrator, $"""
            CREATE ROLE outbound_retirement LOGIN PASSWORD '{retireSettings.Password}';
            GRANT CONNECT ON DATABASE {PostgresFixture.Quote(postgres.DatabaseName)} TO outbound_retirement;
            GRANT USAGE ON SCHEMA platform TO outbound_retirement;
            GRANT EXECUTE ON FUNCTION platform.attest_outbound_retirement(uuid,uuid,uuid,uuid,uuid) TO outbound_retirement;
            """);
        await Sql("""
            INSERT INTO integration.outbound_operator_scopes(login_oid,login_name,tenant_id,installation_id,purpose,issuer_id,staff_issuer,staff_subject)
            VALUES('outbound_retirement'::regrole::oid,'outbound_retirement',$1,$2,'panel',$3,'issuer','subject')
            """, tenant, installation, trustedIssuer);
        await using var issuerOwner = new NpgsqlConnection(retireSettings.ConnectionString);
        await issuerOwner.OpenAsync();
        await using var attest = new NpgsqlCommand("SELECT platform.attest_outbound_retirement($1,$2,$3,$4,$5)", issuerOwner);
        foreach (var parameter in new[] { tenant, installation, operation, Guid.NewGuid(), Guid.NewGuid() }) attest.Parameters.Add(new NpgsqlParameter { Value = parameter });
        Assert.Equal("OUTBOUND_RETIREMENT_ATTESTED", await attest.ExecuteScalarAsync());
        Assert.Equal("OUTBOUND_RETIREMENT_ATTESTED", await attest.ExecuteScalarAsync());
        Assert.Equal(1L, await Sql("SELECT count(*) FROM integration.outbound_retirements WHERE tenant_id=$1 AND attested_at IS NULL", tenant));
        Assert.Equal(DBNull.Value,await Sql("SELECT issuer_all_tokens_expire_by FROM integration.outbound_retirements WHERE registration_id=$1",operation));
        Assert.Equal(0,issuerLeaks);
        Assert.Equal(0,receiverLeaks);

    }
}
