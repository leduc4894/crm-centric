using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Integration.Fixtures;
using Npgsql;
using Platform.Infrastructure.Integration;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

[Collection("Container runtime")]
public sealed class KeycloakContainerTests(ContainerImages images)
{
    [Fact]
    public async Task Service_client_profile_binds_access_token_and_introspection_to_configured_client()
    {
        await using var stack=new IdpStack(images);
        await stack.Start();
        using var admin=await stack.Admin();
        var clientId="fixture-service-"+Guid.NewGuid().ToString("N");
        var secret=Guid.NewGuid().ToString("N");
        var receiverSecret=Guid.NewGuid().ToString("N");
        var gateSecret=Guid.NewGuid().ToString("N");
        using (var createReceiver=await admin.PostAsJsonAsync("admin/realms/crm-local/clients",new {
            clientId="fixture-receiver",secret=receiverSecret,enabled=true,protocol="openid-connect",publicClient=false,
            serviceAccountsEnabled=false,standardFlowEnabled=false,directAccessGrantsEnabled=false
        })) Assert.Equal(HttpStatusCode.Created,createReceiver.StatusCode);
        using (var createGate=await admin.PostAsJsonAsync("admin/realms/crm-local/clients",new {
            clientId="fixture-crm-gate",secret=gateSecret,enabled=true,protocol="openid-connect",publicClient=false,
            serviceAccountsEnabled=false,standardFlowEnabled=false,directAccessGrantsEnabled=false
        })) Assert.Equal(HttpStatusCode.Created,createGate.StatusCode);
        var client=new {
            clientId, secret, enabled=true, protocol="openid-connect", publicClient=false,
            serviceAccountsEnabled=true, standardFlowEnabled=false, directAccessGrantsEnabled=false,
            protocolMappers=new object[] {
                new { name="service-client-identity", protocol="openid-connect", protocolMapper="oidc-hardcoded-claim-mapper", consentRequired=false,
                    config=new Dictionary<string,string> { ["claim.name"]="client_id",["claim.value"]=clientId,["jsonType.label"]="String",["access.token.claim"]="true",["id.token.claim"]="false",["userinfo.token.claim"]="false",["introspection.token.claim"]="true" } },
                new { name="receiver-audience", protocol="openid-connect", protocolMapper="oidc-audience-mapper", consentRequired=false,
                    config=new Dictionary<string,string> { ["included.custom.audience"]="fixture-receiver",["access.token.claim"]="true",["id.token.claim"]="false" } },
                new { name="gate-audience", protocol="openid-connect", protocolMapper="oidc-audience-mapper", consentRequired=false,
                    config=new Dictionary<string,string> { ["included.custom.audience"]="fixture-crm-gate",["access.token.claim"]="true",["id.token.claim"]="false" } }
            }
        };
        using var create=await admin.PostAsJsonAsync("admin/realms/crm-local/clients",client);
        Assert.Equal(HttpStatusCode.Created,create.StatusCode);
        using var issuer=new HttpClient { BaseAddress=new Uri(stack.BaseUrl+"/") };
        using var tokenResponse=await issuer.PostAsync("realms/crm-local/protocol/openid-connect/token",new FormUrlEncodedContent(new Dictionary<string,string> {
            ["grant_type"]="client_credentials",["client_id"]=clientId,["client_secret"]=secret,
            ["claims"]="{\"access_token\":{\"client_id\":{\"value\":\"forged-client\"}}}"
        }));
        Assert.Equal(HttpStatusCode.OK,tokenResponse.StatusCode);
        using var envelope=JsonDocument.Parse(await tokenResponse.Content.ReadAsByteArrayAsync());
        var token=envelope.RootElement.GetProperty("access_token").GetString()!;
        var jwt=new JsonWebTokenHandler().ReadJsonWebToken(token);
        var jwksBytes=await issuer.GetByteArrayAsync("realms/crm-local/protocol/openid-connect/certs");
        using var keys=JsonDocument.Parse(jwksBytes);
        var jwk=Assert.Single(keys.RootElement.GetProperty("keys").EnumerateArray(),item => item.GetProperty("kid").GetString()==jwt.Kid);
        using var rsa=System.Security.Cryptography.RSA.Create();
        rsa.ImportParameters(new System.Security.Cryptography.RSAParameters {
            Modulus=Base64UrlEncoder.DecodeBytes(jwk.GetProperty("n").GetString()!),Exponent=Base64UrlEncoder.DecodeBytes(jwk.GetProperty("e").GetString()!)
        });
        var verified=await Platform.Api.Integration.IntegrationActionTokenValidator.ValidateAsync(token,stack.BaseUrl+"/realms/crm-local","fixture-receiver",
            [new RsaSecurityKey(rsa) { KeyId=jwt.Kid }],[SecurityAlgorithms.RsaSha256]);
        Assert.NotNull(verified);
        var privateRanges=new[] { "10.0.0.0/8","172.16.0.0/12","192.168.0.0/16" }.Select(System.Net.IPNetwork.Parse).ToArray();
        var privateAddress=NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus==OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .First(a => a.AddressFamily==AddressFamily.InterNetwork && privateRanges.Any(range => range.Contains(a)));
        using var tlsKey=RSA.Create(2048); var tlsRequest=new CertificateRequest("CN=issuer-fixture.test",tlsKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var tlsNames=new SubjectAlternativeNameBuilder(); tlsNames.AddDnsName("issuer-fixture.test"); tlsRequest.CertificateExtensions.Add(tlsNames.Build());
        tlsRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        tlsRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|X509KeyUsageFlags.KeyCertSign,true));
        using var tls=tlsRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        var jwksBuilder=WebApplication.CreateBuilder(); jwksBuilder.Logging.ClearProviders();
        jwksBuilder.WebHost.ConfigureKestrel(server => server.Listen(privateAddress,0,listen => listen.UseHttps(tls)));
        await using (var jwksServer=jwksBuilder.Build())
        {
            jwksServer.Run(async context => { context.Response.ContentType="application/json"; await context.Response.Body.WriteAsync(jwksBytes); });
            await jwksServer.StartAsync(); var jwksOrigin=$"https://issuer-fixture.test:{new Uri(jwksServer.Urls.Single()).Port}";
            using var jwksClient=new Platform.Api.Integration.IntegrationJwksClient(new Uri(jwksOrigin+"/jwks"),[jwksOrigin],[System.Net.IPNetwork.Parse(privateAddress+"/32")],(_,_) => Task.FromResult(new[] { privateAddress }),tls);
            using var liveKeys=await jwksClient.FetchAsync(Guid.NewGuid(),default);
            Assert.NotNull(await Platform.Api.Integration.IntegrationActionTokenValidator.ValidateAsync(token,stack.BaseUrl+"/realms/crm-local","fixture-receiver",liveKeys.Keys,[SecurityAlgorithms.RsaSha256]));
        }
        var bytes=Base64UrlEncoder.DecodeBytes(jwt.EncodedPayload);
        try
        {
            using var payload=JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties=false });
            Assert.Equal("Bearer",payload.RootElement.GetProperty("typ").GetString());
            Assert.Equal(clientId,payload.RootElement.GetProperty("client_id").GetString());
            Assert.True(Platform.Api.Integration.IntegrationActionTokenValidator.ValidAudience(payload.RootElement.GetProperty("aud"),"fixture-receiver"));
            Assert.True(Platform.Api.Integration.IntegrationActionTokenValidator.ValidAudience(payload.RootElement.GetProperty("aud"),"fixture-crm-gate"));
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
        async Task<JsonDocument> Introspect(string caller,string password,string candidate)
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,"realms/crm-local/protocol/openid-connect/token/introspect");
            request.Headers.Authorization=new AuthenticationHeaderValue("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(caller+":"+password)));
            request.Content=new FormUrlEncodedContent(new Dictionary<string,string> { ["token"]=candidate });
            using var response=await issuer.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(),new JsonDocumentOptions { AllowDuplicateProperties=false });
        }
        using (var unauthorized=await Introspect(clientId,secret,token)) Assert.False(unauthorized.RootElement.GetProperty("active").GetBoolean());
        using var result=await Introspect("fixture-crm-gate",gateSecret,token);
        Assert.True(result.RootElement.GetProperty("active").GetBoolean());
        Assert.Equal(clientId,result.RootElement.GetProperty("client_id").GetString());
        Assert.True(Platform.Api.Integration.IntegrationIntrospectionVerifier.Matches(JsonSerializer.SerializeToUtf8Bytes(result.RootElement),verified));
        using var revoke=new HttpRequestMessage(HttpMethod.Post,"realms/crm-local/protocol/openid-connect/revoke");
        revoke.Headers.Authorization=new AuthenticationHeaderValue("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(clientId+":"+secret)));
        revoke.Content=new FormUrlEncodedContent(new Dictionary<string,string> { ["token"]=token,["token_type_hint"]="access_token" });
        using var revokedResponse=await issuer.SendAsync(revoke);
        Assert.Equal(HttpStatusCode.OK,revokedResponse.StatusCode);
        using var revoked=await Introspect("fixture-crm-gate",gateSecret,token);
        Assert.False(revoked.RootElement.GetProperty("active").GetBoolean());
        using var secondResponse=await issuer.PostAsync("realms/crm-local/protocol/openid-connect/token",new FormUrlEncodedContent(new Dictionary<string,string> {
            ["grant_type"]="client_credentials",["client_id"]=clientId,["client_secret"]=secret
        }));
        Assert.Equal(HttpStatusCode.OK,secondResponse.StatusCode);
        using var secondEnvelope=JsonDocument.Parse(await secondResponse.Content.ReadAsByteArrayAsync());
        var secondToken=secondEnvelope.RootElement.GetProperty("access_token").GetString()!;
        using (var beforeDisable=await Introspect("fixture-crm-gate",gateSecret,secondToken)) Assert.True(beforeDisable.RootElement.GetProperty("active").GetBoolean());
        var internalId=create.Headers.Location!.Segments.Last();
        using var keycloak=Platform.Infrastructure.Integration.KeycloakClientDisable.CreateLoopbackFixture(new Uri(stack.BaseUrl+"/"));
        Assert.False(await keycloak.DisableAsync(admin.DefaultRequestHeaders.Authorization!.Parameter!,"crm-local",Guid.Parse(internalId),clientId+"-wrong",Guid.NewGuid(),default));
        using (var afterMismatch=await Introspect("fixture-crm-gate",gateSecret,secondToken)) Assert.True(afterMismatch.RootElement.GetProperty("active").GetBoolean());
        var disableTarget=new Platform.Infrastructure.Integration.InstallationDisableIssuer(stack.BaseUrl+"/realms/crm-local",clientId,"fixture-receiver",stack.BaseUrl,"crm-local",Guid.Parse(internalId),Guid.NewGuid());
        Assert.False(await Platform.Infrastructure.Integration.InstallationDisableIssuerAdapter.DisableAsync(disableTarget with { Issuer=stack.BaseUrl+"/realms/wrong" },stack.BaseUrl,"crm-local",keycloak,admin.DefaultRequestHeaders.Authorization!.Parameter!,default));
        await ReconcileRealKeycloakAndVaultAsync(stack.BaseUrl,disableTarget,keycloak,admin.DefaultRequestHeaders.Authorization!.Parameter!);
        using var oldToken=await Introspect("fixture-crm-gate",gateSecret,secondToken);
        Assert.False(oldToken.RootElement.GetProperty("active").GetBoolean());
        Assert.NotNull(await Platform.Api.Integration.IntegrationActionTokenValidator.ValidateAsync(secondToken,stack.BaseUrl+"/realms/crm-local","fixture-receiver",
            [new RsaSecurityKey(rsa) { KeyId=jwt.Kid }],[SecurityAlgorithms.RsaSha256]));
        using var afterDisable=await issuer.PostAsync("realms/crm-local/protocol/openid-connect/token",new FormUrlEncodedContent(new Dictionary<string,string> {
            ["grant_type"]="client_credentials",["client_id"]=clientId,["client_secret"]=secret
        }));
        Assert.NotEqual(HttpStatusCode.OK,afterDisable.StatusCode);
        var logs=await ContainerImages.Docker(false,"logs",stack.Keycloak);
        var capture=logs.Output+logs.Error;
        Assert.False(new[] { secret,receiverSecret,gateSecret,token,secondToken }.Any(capture.Contains),"Sensitive issuer material detected; capture withheld.");
    }

    private static async Task ReconcileRealKeycloakAndVaultAsync(string issuerOrigin,InstallationDisableIssuer target,KeycloakClientDisable keycloak,string adminToken)
    {
        await using var db=new PostgresFixture(durableCommits:true); await db.InitializeAsync();
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        await using (var context=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options)) await context.Database.MigrateAsync();
        async Task<object?> Exec(NpgsqlConnection connection,string sql,params object[] args)
        {
            await using var command=new NpgsqlCommand(sql,connection); foreach (var arg in args) command.Parameters.AddWithValue(arg);
            return await command.ExecuteScalarAsync();
        }
        var tenant=Guid.NewGuid(); const string actorIssuer="fixture-issuer",actorSubject="fixture-operator";
        await Exec(owner,"SELECT platform.create_tenant_with_owner($1,'Example',$2,$3,'seed')",tenant,actorIssuer,actorSubject);
        await Exec(owner,"INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES($1,$2,'active','fixture')",actorIssuer,actorSubject);
        var receipt=await InstallationStore.CreateAsync(owner,tenant,actorIssuer,actorSubject,Guid.NewGuid(),"https://example.test/manifest",Guid.NewGuid(),default);
        var installation=receipt.InstallationId; var generation=Guid.NewGuid(); var credential=Guid.NewGuid();
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        await Exec(owner,"INSERT INTO platform.installation_manifest_snapshots(tenant_id,installation_id,manifest_bytes,manifest_hash,module_id,version,requested_scopes,requested_origins,schema_origins,trust_revision,sidecar_bytes,sidecar_hash,publisher_key_id,sidecar_url) VALUES($1,$2,convert_to('fixture','UTF8'),repeat('a',64),'com.example.demo','1.0.0',ARRAY[]::text[],ARRAY['https://example.test'],ARRAY[]::text[],1,convert_to('sidecar','UTF8'),encode(sha256(convert_to('sidecar','UTF8')),'hex'),'key-1','https://example.test/a.sig.json')",tenant,installation);
        await Exec(owner,"INSERT INTO platform.installation_approvals(tenant_id,installation_id,approval_revision,manifest_hash,schema_hashes,granted_scopes,approved_origins,trust_revision,actor_issuer,actor_subject,correlation_id) VALUES($1,$2,3,repeat('a',64),ARRAY[]::text[],ARRAY[]::text[],ARRAY['https://example.test'],1,$3,$4,$5)",tenant,installation,actorIssuer,actorSubject,Guid.NewGuid());
        await Exec(owner,"INSERT INTO platform.installation_credential_intents(tenant_id,operation_id,installation_id,work_id,approval_revision,generation_id,purpose,binding_fingerprint,actor_issuer,actor_subject,correlation_id,state,vault_version) SELECT $1,$3,$2,w.id,3,$4,'challenge',repeat('a',64),$5,$6,$7,'stored',1 FROM platform.installation_work w WHERE w.tenant_id=$1 AND w.installation_id=$2",tenant,installation,credential,generation,actorIssuer,actorSubject,Guid.NewGuid());
        await Exec(owner,"UPDATE platform.installations SET phase='active',revision=6,active_approval_revision=3,active_generation_id=$2,last_health_at=clock_timestamp() WHERE tenant_id=$1 AND id=$3",tenant,generation,installation);
        await Exec(owner,"INSERT INTO platform.installation_issuer_bindings(tenant_id,installation_id,approval_revision,generation_id,receiver_id,receiver_revision,issuer,client_id,audience,admin_origin,realm,client_uuid,correlation_id) VALUES($1,$2,3,$3,$4,1,$5,$6,$7,$8,$9,$10,$11)",tenant,installation,generation,Guid.NewGuid(),target.Issuer,target.ClientId,target.Audience,issuerOrigin,target.Realm,target.ClientUuid,Guid.NewGuid());
        Assert.Equal("pending",await Exec(owner,"SELECT platform.begin_installation_disable($1,$2,$3,$4,6,$5)",tenant,installation,actorIssuer,actorSubject,Guid.NewGuid()));
        await using var databaseAdmin=new NpgsqlConnection(db.AdminConnectionString); await databaseAdmin.OpenAsync();
        var role="disable_"+Guid.NewGuid().ToString("N"); var password=Guid.NewGuid().ToString("N");
        await Exec(databaseAdmin,$"CREATE ROLE {PostgresFixture.Quote(role)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(role)}");
        await DatabaseRoleGrants.ApplyInstallationDisableRuntimeAsync(owner,role,db.ApplicationRole,default);
        var options=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=role,Password=password,Pooling=false };
        await using var worker=new NpgsqlConnection(options.ConnectionString); await worker.OpenAsync();
        await using var vault=new VaultFixture(); await vault.StartAsync();
        using var administrator=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
        using var secrets=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateRetirementWorkerAsync(),allowInsecureLoopback:true);
        var binding=new VaultSecretBinding(credential,generation,"challenge",new string('a',64)); var key=RandomNumberGenerator.GetBytes(32);
        try
        {
            Assert.Equal(VaultCreateResult.Created,await administrator.CreateAsync(binding,key,default));
            Task<bool> Disable(InstallationDisableIssuer selected,CancellationToken ct) => InstallationDisableIssuerAdapter.DisableAsync(selected,issuerOrigin,target.Realm,keycloak,adminToken,ct);
            try { await InstallationDisableWorker.RunAuthorizedAsync(worker,role,db.ApplicationRole,tenant,installation,6,Disable,secrets,() => true,default); }
            catch (VaultSecretException error) when (error.Reason=="VAULT_RETIRE_UNKNOWN") { }
            var state=await Exec(owner,"SELECT state FROM platform.installation_disable_intents WHERE tenant_id=$1 AND installation_id=$2",tenant,installation);
            if (Equals(state,"revoking"))
            {
                await Task.Delay(1200);
                await Exec(owner,"UPDATE platform.installation_disable_intents SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND installation_id=$2",tenant,installation);
                Assert.True(await InstallationDisableWorker.RunAuthorizedAsync(worker,role,db.ApplicationRole,tenant,installation,6,Disable,secrets,() => true,default));
            }
            Assert.Equal("completed",await Exec(owner,"SELECT state FROM platform.installation_disable_intents WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
            Assert.Equal("vault_retired",await Exec(owner,"SELECT state FROM platform.installation_credential_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,credential));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
    [Fact]
    public async Task Nonlocal_hostname_fails_before_startup_without_secret_output()
    {
        using var secrets = new LocalSecretFixture();
        var result = await ContainerImages.Docker(false, "run", "--rm",
            "--mount", $"type=bind,source={secrets.ApplicationFile},target=/run/secrets/idp_db_password,readonly",
            "--mount", $"type=bind,source={secrets.MigratorFile},target=/run/secrets/idp_admin_password,readonly",
            "--env", "KC_HOSTNAME=http://example.com:8080", images.Keycloak, "--help");
        Assert.NotEqual(0, result.ExitCode);
        using var error = JsonDocument.Parse(result.Error);
        Assert.Equal("LOCAL_CONFIGURATION_INVALID", error.RootElement.GetProperty("reasonToken").GetString());
        Assert.True(Guid.TryParseExact(error.RootElement.GetProperty("correlationId").GetString(), "N", out _));
    }

    [Fact]
    public async Task Idp_database_initializer_creates_nonprivileged_owner()
    {
        await using var stack = new IdpStack(images);
        await stack.Start(databaseOnly: true);
        await stack.AssertDatabaseRole();
    }

    [Fact]
    public async Task Cold_import_has_two_pkce_clients_and_canonical_discovery()
    {
        await using var stack = new IdpStack(images);
        await stack.Start();
        await AssertDiscovery(stack);
        using var admin = await stack.Admin();
        var clients = await admin.GetFromJsonAsync<JsonElement>("admin/realms/crm-local/clients");
        foreach (var (name, port) in new[] { ("crm-web-local", 5173), ("demo-module-local", 5180) })
        {
            var client = Assert.Single(clients.EnumerateArray(), x => x.GetProperty("clientId").GetString() == name);
            Assert.True(client.GetProperty("publicClient").GetBoolean());
            Assert.True(client.GetProperty("standardFlowEnabled").GetBoolean());
            Assert.Equal("S256", client.GetProperty("attributes").GetProperty("pkce.code.challenge.method").GetString());
            Assert.False(client.GetProperty("directAccessGrantsEnabled").GetBoolean());
            Assert.False(client.GetProperty("implicitFlowEnabled").GetBoolean());
            Assert.False(client.GetProperty("serviceAccountsEnabled").GetBoolean());
            Assert.False(client.TryGetProperty("secret", out _));
            Assert.Equal(new[] { $"http://localhost:{port}/auth/callback" }, client.GetProperty("redirectUris").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(new[] { $"http://localhost:{port}" }, client.GetProperty("webOrigins").EnumerateArray().Select(x => x.GetString()));
        }
        var crm = Assert.Single(clients.EnumerateArray(), x => x.GetProperty("clientId").GetString() == "crm-web-local");
        Assert.Equal("http://localhost:5173/", crm.GetProperty("attributes").GetProperty("post.logout.redirect.uris").GetString());
        var crmId = crm.GetProperty("id").GetString();
        var mappers = await admin.GetFromJsonAsync<JsonElement>($"admin/realms/crm-local/clients/{crmId}/protocol-mappers/models");
        var mapper = Assert.Single(mappers.EnumerateArray(), x => x.GetProperty("name").GetString() == "crm-api-audience");
        Assert.Equal("oidc-audience-mapper", mapper.GetProperty("protocolMapper").GetString());
        var config = mapper.GetProperty("config");
        Assert.Equal("crm-api", config.GetProperty("included.custom.audience").GetString());
        Assert.Equal("true", config.GetProperty("access.token.claim").GetString());
        Assert.Equal("false", config.GetProperty("id.token.claim").GetString());
        Assert.Empty((await admin.GetFromJsonAsync<JsonElement>("admin/realms/crm-local/users")).EnumerateArray());
        await stack.AssertDatabaseIsolation();
        Assert.Equal("ready", await stack.InspectRealm());
    }

    [Fact]
    public async Task Warm_start_preserves_realm_and_detects_drift()
    {
        await using var stack = new IdpStack(images);
        await stack.Start();
        using var admin = await stack.Admin();
        var before = await admin.GetFromJsonAsync<JsonElement>("admin/realms/crm-local");
        Assert.Equal("ready", await stack.InspectRealm());
        await stack.Restart();
        Assert.Equal("ready", await stack.InspectRealm());
        // Fetch a fresh management token after restart; no token survives in files.
        using var warmAdmin = await stack.Admin();
        var clients = await warmAdmin.GetFromJsonAsync<JsonElement>("admin/realms/crm-local/clients?clientId=crm-web-local");
        var id = clients[0].GetProperty("id").GetString();
        using (var enablePassword = await warmAdmin.PutAsJsonAsync($"admin/realms/crm-local/clients/{id}", new { directAccessGrantsEnabled = true }))
            Assert.Equal(HttpStatusCode.NoContent, enablePassword.StatusCode);
        await stack.Restart();
        using var grantAdmin = await stack.Admin();
        var persistedGrant = await grantAdmin.GetFromJsonAsync<JsonElement>($"admin/realms/crm-local/clients/{id}");
        Assert.True(persistedGrant.GetProperty("directAccessGrantsEnabled").GetBoolean());
        Assert.Equal("drift", await stack.InspectRealm());
        using (var disablePassword = await grantAdmin.PutAsJsonAsync($"admin/realms/crm-local/clients/{id}", new { directAccessGrantsEnabled = false }))
            Assert.Equal(HttpStatusCode.NoContent, disablePassword.StatusCode);
        Assert.Equal("ready", await stack.InspectRealm());
        var mappers = await grantAdmin.GetFromJsonAsync<JsonElement>($"admin/realms/crm-local/clients/{id}/protocol-mappers/models");
        var mapper = Assert.Single(mappers.EnumerateArray(), x => x.GetProperty("name").GetString() == "crm-api-audience");
        using var response = await grantAdmin.DeleteAsync($"admin/realms/crm-local/clients/{id}/protocol-mappers/models/{mapper.GetProperty("id").GetString()}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await stack.Restart();
        using var driftAdmin = await stack.Admin();
        var after = await driftAdmin.GetFromJsonAsync<JsonElement>("admin/realms/crm-local");
        Assert.Equal(before.GetProperty("id").GetString(), after.GetProperty("id").GetString());
        Assert.Equal("drift", await stack.InspectRealm());
        var persisted = await driftAdmin.GetFromJsonAsync<JsonElement>($"admin/realms/crm-local/clients/{id}/protocol-mappers/models");
        Assert.DoesNotContain(persisted.EnumerateArray(), x => x.GetProperty("name").GetString() == "crm-api-audience");
        await ContainerImages.Docker("stop", stack.Keycloak);
        Assert.Equal("unavailable", await stack.InspectRealm());
    }

    [Fact]
    public async Task Host_port_override_changes_discovery_consistently()
    {
        await using var stack = new IdpStack(images);
        await stack.Start();
        Assert.NotEqual(8080, stack.Port);
        await AssertDiscovery(stack);
        Assert.Equal("ready", await stack.InspectRealm());
    }

    private static async Task AssertDiscovery(IdpStack stack)
    {
        using var client = new HttpClient();
        using var response = await client.GetAsync(stack.BaseUrl + "/realms/crm-local/.well-known/openid-configuration");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var discovery = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(stack.BaseUrl + "/realms/crm-local", discovery.GetProperty("issuer").GetString());
        foreach (var key in new[] { "authorization_endpoint", "token_endpoint", "end_session_endpoint", "jwks_uri" })
            Assert.StartsWith(stack.BaseUrl + "/realms/crm-local/", discovery.GetProperty(key).GetString());
        var jwks = await client.GetFromJsonAsync<JsonElement>(discovery.GetProperty("jwks_uri").GetString());
        Assert.NotEmpty(jwks.GetProperty("keys").EnumerateArray());
        foreach (var key in jwks.GetProperty("keys").EnumerateArray())
            foreach (var field in new[] { "d", "p", "q", "dp", "dq", "qi", "k" }) Assert.False(key.TryGetProperty(field, out _));
    }

    private sealed class IdpStack(ContainerImages images) : IAsyncDisposable
    {
        private readonly string name = "crm-task5-" + Guid.NewGuid().ToString("N");
        private readonly string directory = Path.Combine(Path.GetTempPath(), "crm-idp-" + Guid.NewGuid().ToString("N"));
        private readonly string dbAdmin = Guid.NewGuid().ToString("N");
        private readonly string dbPassword = Guid.NewGuid().ToString("N");
        private readonly string adminPassword = Guid.NewGuid().ToString("N");
        public string Keycloak => name + "-keycloak";
        public int Port { get; } = FreePort();
        public string BaseUrl => "http://localhost:" + Port;
        private string Db => name + "-db";
        private static int FreePort() { using var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); return ((IPEndPoint)l.LocalEndpoint).Port; }
        private string Mount(string file, string destination) => $"type=bind,source={directory}/{file},target={destination},readonly";
        public async Task Start(bool databaseOnly = false)
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (var (file, value) in new[] { ("db-admin", dbAdmin), ("db-password", dbPassword), ("admin-password", adminPassword) })
            {
                File.WriteAllText(Path.Combine(directory, file), value);
                File.SetUnixFileMode(Path.Combine(directory, file), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            await ContainerImages.Docker("network", "create", name);
            await ContainerImages.Docker("run", "--detach", "--name", Db, "--network", name, "--publish", "127.0.0.1::5432",
                "--env", "POSTGRES_PASSWORD_FILE=/run/secrets/idp_db_admin_password", "--env", "LOCAL_DATABASE_SERVICE=idp-db",
                "--mount", Mount("db-admin", "/run/secrets/idp_db_admin_password"),
                "--env", "LOCAL_IDP_DB_PASSWORD_FILE=/run/secrets/idp_db_password",
                "--mount", Mount("db-password", "/run/secrets/idp_db_password"), images.Postgres);
            for (var i = 0; i < 100; i++)
            {
                if ((await ContainerImages.Docker(false, "exec", Db, "pg_isready", "-h", "127.0.0.1", "-U", "postgres")).ExitCode == 0) break;
                await Task.Delay(300);
            }
            if (databaseOnly) return;
            await ContainerImages.Docker("run", "--detach", "--name", Keycloak, "--network", name, "--publish", $"127.0.0.1:{Port}:8080",
                "--env", "KC_DB_URL=jdbc:postgresql://" + Db + ":5432/keycloak", "--env", "KC_DB_USERNAME=keycloak",
                "--env", "KC_BOOTSTRAP_ADMIN_USERNAME=local-admin", "--env", "KC_HOSTNAME=" + BaseUrl,
                "--env", "JAVA_OPTS_KC_HEAP=-Xms64m -Xmx512m",
                "--mount", Mount("db-password", "/run/secrets/idp_db_password"), "--mount", Mount("admin-password", "/run/secrets/idp_admin_password"),
                images.Keycloak, "start-dev", "--import-realm");
            await Ready();
        }
        public async Task Restart() { await ContainerImages.Docker("restart", Keycloak); await Ready(); }
        private async Task Ready()
        {
            for (var i = 0; i < 160; i++)
            {
                if ((await ContainerImages.Docker(false, "exec", Keycloak, "/usr/local/bin/keycloak-healthcheck.sh")).ExitCode == 0) return;
                if (!(await ContainerImages.Inspect(Keycloak)).GetProperty("State").GetProperty("Running").GetBoolean()) break;
                await Task.Delay(500);
            }
            var capture = await ContainerImages.Docker("logs", Keycloak);
            ContainerImages.SavePrivateCapture("idp-startup", capture.Output + capture.Error);
            Assert.Fail("Keycloak did not become management-ready; private capture retained.");
        }
        public async Task<HttpClient> Admin()
        {
            var client = new HttpClient { BaseAddress = new Uri(BaseUrl + "/") };
            using var tokenResponse = await client.PostAsync("realms/master/protocol/openid-connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["grant_type"] = "password", ["client_id"] = "admin-cli", ["username"] = "local-admin", ["password"] = adminPassword }));
            Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
            var token = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.GetProperty("access_token").GetString());
            return client;
        }
        private async Task<string> AdminConnection()
        {
            var inspect = await ContainerImages.Inspect(Db);
            var port = int.Parse(inspect.GetProperty("NetworkSettings").GetProperty("Ports").GetProperty("5432/tcp")[0].GetProperty("HostPort").GetString()!);
            return new NpgsqlConnectionStringBuilder { Host = "127.0.0.1", Port = port, Database = "postgres", Username = "postgres", Password = dbAdmin }.ConnectionString;
        }
        public async Task AssertDatabaseRole()
        {
            await using var connection = new NpgsqlConnection(await AdminConnection());
            await connection.OpenAsync();
            await using var sql = new NpgsqlCommand("SELECT rolcanlogin AND NOT rolsuper AND NOT rolcreatedb AND NOT rolcreaterole AND NOT rolreplication AND NOT rolbypassrls FROM pg_roles WHERE rolname='keycloak'", connection);
            Assert.Equal(true, await sql.ExecuteScalarAsync());
            sql.CommandText = "SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname='keycloak'";
            Assert.Equal("keycloak", await sql.ExecuteScalarAsync());
            await using var owner = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(await AdminConnection())
                { Database = "keycloak", Username = "keycloak", Password = dbPassword }.ConnectionString);
            await owner.OpenAsync();
            await using var schema = new NpgsqlCommand("SELECT pg_get_userbyid(nspowner) FROM pg_namespace WHERE nspname='public'", owner);
            Assert.Equal("keycloak", await schema.ExecuteScalarAsync());
        }
        public async Task AssertDatabaseIsolation()
        {
            await AssertDatabaseRole();
            var mounts = (await ContainerImages.Inspect(Keycloak)).GetProperty("Mounts").EnumerateArray().Select(x => x.GetProperty("Destination").GetString()).ToArray();
            Assert.Equal(new[] { "/run/secrets/idp_db_password", "/run/secrets/idp_admin_password" }.Order(), mounts.Order());
        }
        public async Task<string> InspectRealm()
        {
            var start = new ProcessStartInfo("python3") { WorkingDirectory = ContainerImages.Root, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-c", "import sys; sys.path.insert(0, 'scripts/local'); from realm import AdminSecretFiles, inspect_realm; from pathlib import Path; r=inspect_realm(sys.argv[1], AdminSecretFiles(Path(sys.argv[2])), 8); assert r.reason_token == {'ready':None, 'drift':'LOCAL_REALM_DRIFT', 'unavailable':'LOCAL_IDP_NOT_READY'}[r.status]; assert len(r.correlation_id)==32; print(r.status)", BaseUrl, Path.Combine(directory, "admin-password") }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, "Realm helper failed; raw output withheld.");
            Assert.True((await error).Length == 0, "Realm helper emitted diagnostics; capture withheld.");
            return (await output).Trim();
        }
        public async ValueTask DisposeAsync()
        {
            var leaked = false;
            foreach (var container in new[] { Keycloak, Db })
            {
                var logs = await ContainerImages.Docker(false, "logs", container);
                var capture = logs.Output + logs.Error + (await ContainerImages.Docker(false, "inspect", container)).Output;
                foreach (var secret in new[] { dbAdmin, dbPassword, adminPassword }) leaked |= capture.Contains(secret, StringComparison.Ordinal);
            }
            await ContainerImages.Docker(false, "rm", "--force", "--volumes", Keycloak, Db);
            await ContainerImages.Docker(false, "network", "rm", name);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
            Assert.False(leaked, "Sensitive sentinel detected; capture withheld.");
        }
    }
}
