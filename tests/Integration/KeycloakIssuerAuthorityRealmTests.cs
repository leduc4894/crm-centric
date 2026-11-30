using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Integration.Fixtures;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class KeycloakIssuerAuthorityRealmTests
{
    [Fact]
    public async Task Module_authority_can_prepare_disabled_identity_but_cannot_install_inline_mappers_or_manage_browser_realm()
    {
        await using var issuer = new KeycloakGateFixture();
        await issuer.StartAsync("https://receiver.example", default);
        using var bootstrap = new HttpClient { BaseAddress = issuer.Endpoint };
        bootstrap.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issuer.AdminToken);
        const string realm = "modules";
        const string authorityId = "crm-preparation-authority";
        var password = Guid.NewGuid().ToString("N");
        using var createRealm = await bootstrap.PostAsJsonAsync("admin/realms", new { realm, enabled = true, sslRequired = "none" });
        Assert.Equal(HttpStatusCode.Created, createRealm.StatusCode);
        var realmPath = $"admin/realms/{realm}";
        using var createAuthority = await bootstrap.PostAsJsonAsync($"{realmPath}/clients", new {
            clientId = authorityId, secret = password, enabled = true, publicClient = false, serviceAccountsEnabled = true,
            standardFlowEnabled = false, directAccessGrantsEnabled = false, fullScopeAllowed = true
        });
        Assert.Equal(HttpStatusCode.Created, createAuthority.StatusCode);
        var authorityUuid = createAuthority.Headers.Location!.Segments.Last();
        using var account = JsonDocument.Parse(await bootstrap.GetByteArrayAsync($"{realmPath}/clients/{authorityUuid}/service-account-user"));
        using var management = JsonDocument.Parse(await bootstrap.GetByteArrayAsync($"{realmPath}/clients?clientId=realm-management"));
        var managementUuid = Assert.Single(management.RootElement.EnumerateArray()).GetProperty("id").GetString();
        using var role = JsonDocument.Parse(await bootstrap.GetByteArrayAsync($"{realmPath}/clients/{managementUuid}/roles/manage-clients"));
        var accountUuid = account.RootElement.GetProperty("id").GetString();
        using var assign = await bootstrap.PostAsJsonAsync($"{realmPath}/users/{accountUuid}/role-mappings/clients/{managementUuid}", new[] { role.RootElement });
        Assert.Equal(HttpStatusCode.NoContent, assign.StatusCode);
        using var scopes = JsonDocument.Parse(await bootstrap.GetByteArrayAsync($"{realmPath}/client-scopes"));
        var adminScope = scopes.RootElement.EnumerateArray().Single(s => s.GetProperty("name").GetString() == "kc-admin-api").GetProperty("id").GetString();
        using var bind = await bootstrap.PutAsync($"{realmPath}/clients/{authorityUuid}/default-client-scopes/{adminScope}", null);
        Assert.Equal(HttpStatusCode.NoContent, bind.StatusCode);

        using var oidc = new HttpClient { BaseAddress = issuer.Endpoint };
        Task<HttpResponseMessage> Token(string clientId, string secret) => oidc.PostAsync($"realms/{realm}/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string,string> { ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_secret"] = secret }));
        using var authenticated = await Token(authorityId, password);
        Assert.Equal(HttpStatusCode.OK, authenticated.StatusCode);
        using var issued = JsonDocument.Parse(await authenticated.Content.ReadAsByteArrayAsync());
        var token = issued.RootElement.GetProperty("access_token").GetString()!;
        using var authority = new HttpClient { BaseAddress = issuer.Endpoint };
        authority.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var browserClients = JsonDocument.Parse(await bootstrap.GetByteArrayAsync($"admin/realms/fixture/clients?clientId={KeycloakGateFixture.GateClientId}"));
        var browserClient = Assert.Single(browserClients.RootElement.EnumerateArray()).GetProperty("id").GetString();
        using var denied = await authority.PutAsJsonAsync($"admin/realms/fixture/clients/{browserClient}", new { enabled = true });
        Assert.Contains(denied.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized });

        // A role held only in the module realm must nevertheless manage multiple clients there.
        var disabledSecret = Guid.NewGuid().ToString("N");
        var disabledUuid = Guid.NewGuid().ToString("D");
        const string disabledId = "module-isolation-probe";
        using var second = await authority.PostAsJsonAsync($"{realmPath}/clients", new {
            id = disabledUuid, clientId = disabledId, secret = disabledSecret, enabled = false,
            publicClient = false, serviceAccountsEnabled = true, standardFlowEnabled = false, directAccessGrantsEnabled = false
        });
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(disabledUuid, second.Headers.Location!.Segments.Last());
        using var ownRealm = JsonDocument.Parse(await authority.GetByteArrayAsync($"{realmPath}/clients/{disabledUuid}"));
        Assert.False(ownRealm.RootElement.GetProperty("enabled").GetBoolean());
        using var refused = await Token(disabledId, disabledSecret);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        using var withMapper = await authority.PostAsJsonAsync($"{realmPath}/clients", new {
            clientId = "module-audience-probe", enabled = false,
            protocolMappers = new[] { new { name = "crm-receiver-audience", protocol = "openid-connect", protocolMapper = "oidc-audience-mapper",
                config = new Dictionary<string,string> { ["included.custom.audience"] = "https://receiver.example", ["access.token.claim"] = "true" } } }
        });
        Assert.Equal(HttpStatusCode.Forbidden, withMapper.StatusCode);
        using var provision = KeycloakClientProvision.CreateLoopbackFixture(issuer.Endpoint);
        var bytes = RandomNumberGenerator.GetBytes(32);
        var correlation = Guid.NewGuid();
        try
        {
            var failed = await Assert.ThrowsAsync<KeycloakClientProvisionException>(() =>
                provision.CreateDisabledAsync(token, realm, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                    "https://receiver.example", "module-gate", [], bytes, correlation, default));
            Assert.Equal("INSTALL_ISSUER_PROVISION_UNKNOWN", failed.Reason);
            Assert.Equal(correlation, failed.CorrelationId);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }

        using var allowAudienceOnly = await bootstrap.PutAsJsonAsync(realmPath, new {
            attributes = new Dictionary<string,string> { ["allowedProtocolMapperTypesForClientAdministrators"] = "oidc-audience-mapper" }
        });
        Assert.Equal(HttpStatusCode.NoContent, allowAudienceOnly.StatusCode);
        const string probeId = "module-native-identity";
        const string expectedAudience = "https://receiver.example";
        var probeSecret = Guid.NewGuid().ToString("N");
        using var createProbe = await authority.PostAsJsonAsync($"{realmPath}/clients", new {
            clientId = probeId, secret = probeSecret, enabled = false, protocol = "openid-connect", publicClient = false,
            serviceAccountsEnabled = true, standardFlowEnabled = false, directAccessGrantsEnabled = false, fullScopeAllowed = false,
            protocolMappers = new[] { new { name = "crm-receiver-audience", protocol = "openid-connect", protocolMapper = "oidc-audience-mapper",
                config = new Dictionary<string,string> { ["included.custom.audience"] = expectedAudience, ["access.token.claim"] = "true" } } }
        });
        Assert.Equal(HttpStatusCode.Created, createProbe.StatusCode);
        var probePath = $"{realmPath}/clients/{createProbe.Headers.Location!.Segments.Last()}";
        // Production preparation removes all realm defaults outside the installation's granted scopes.
        using var defaults = JsonDocument.Parse(await authority.GetByteArrayAsync($"{probePath}/default-client-scopes"));
        foreach (var scope in defaults.RootElement.EnumerateArray())
        {
            using var removed = await authority.DeleteAsync($"{probePath}/default-client-scopes/{scope.GetProperty("id").GetString()}");
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        }
        using var enableFixture = await bootstrap.PutAsJsonAsync(probePath, new { enabled = true });
        Assert.Equal(HttpStatusCode.NoContent, enableFixture.StatusCode);
        using var stripped = await Token(probeId, probeSecret);
        Assert.Equal(HttpStatusCode.OK, stripped.StatusCode);
        using var strippedGrant = JsonDocument.Parse(await stripped.Content.ReadAsByteArrayAsync());
        var reader = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler();
        var strippedJwt = reader.ReadJsonWebToken(strippedGrant.RootElement.GetProperty("access_token").GetString());
        Assert.Equal(probeId, strippedJwt.GetClaim("azp").Value);
        Assert.False(strippedJwt.TryGetClaim("client_id", out _));

        var serviceScope = scopes.RootElement.EnumerateArray().Single(scope => scope.GetProperty("name").GetString() == "service_account");
        var serviceScopeUuid = serviceScope.GetProperty("id").GetGuid();
        var serviceScopePath = $"{realmPath}/client-scopes/{serviceScopeUuid:D}";
        using var serviceDefinition = JsonDocument.Parse(await authority.GetByteArrayAsync(serviceScopePath));
        var definition = serviceDefinition.RootElement;
        Assert.Equal(serviceScopeUuid, definition.GetProperty("id").GetGuid());
        Assert.Equal("openid-connect", definition.GetProperty("protocol").GetString());
        Assert.Equal("false", definition.GetProperty("attributes").GetProperty("include.in.token.scope").GetString());
        var pin = new KeycloakModuleIdentityScope(realm, "fixture", serviceScopeUuid);
        Assert.True(pin.Matches(definition));
        Assert.Throws<ArgumentException>(() => new KeycloakModuleIdentityScope("fixture", "fixture", serviceScopeUuid));
        Assert.Throws<ArgumentException>(() => new KeycloakModuleIdentityScope("master", "fixture", serviceScopeUuid));
        Assert.False(new KeycloakModuleIdentityScope(realm, "fixture", Guid.NewGuid()).Matches(definition));
        var drifted = System.Text.Json.Nodes.JsonNode.Parse(definition.GetRawText())!;
        drifted["protocolMappers"]![0]!["config"]!["unexpected"] = "fixture";
        using var changedDefinition = JsonDocument.Parse(drifted.ToJsonString());
        Assert.False(pin.Matches(changedDefinition.RootElement));
        var builtins = definition.GetProperty("protocolMappers").EnumerateArray().ToArray();
        Assert.Equal(new[] { "clientAddress", "clientHost", "client_id" }, builtins
            .Select(m => m.GetProperty("config").GetProperty("claim.name").GetString()).Order(StringComparer.Ordinal));
        foreach (var mapper in builtins)
        {
            Assert.Equal("oidc-usersessionmodel-note-mapper", mapper.GetProperty("protocolMapper").GetString());
            var config = mapper.GetProperty("config");
            Assert.Equal(config.GetProperty("claim.name").GetString(), config.GetProperty("user.session.note").GetString());
            Assert.Equal("true", config.GetProperty("access.token.claim").GetString());
        }
        var identityMapper = builtins.Single(m => m.GetProperty("config").GetProperty("claim.name").GetString() == "client_id");
        var renamed = System.Text.Json.Nodes.JsonNode.Parse(identityMapper.GetRawText())!;
        renamed["name"] = "fixture renamed identity mapper";
        using var forbiddenEdit = await authority.PutAsJsonAsync(
            $"{serviceScopePath}/protocol-mappers/models/{identityMapper.GetProperty("id").GetString()}", renamed);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenEdit.StatusCode);

        using var attach = await authority.PutAsync($"{probePath}/default-client-scopes/{serviceScopeUuid:D}", null);
        Assert.Equal(HttpStatusCode.NoContent, attach.StatusCode);
        var introspectorSecret = Guid.NewGuid().ToString("N");
        using var introspector = await bootstrap.PostAsJsonAsync($"{realmPath}/clients", new {
            clientId = expectedAudience, secret = introspectorSecret, publicClient = false, enabled = true, standardFlowEnabled = false
        });
        Assert.Equal(HttpStatusCode.Created, introspector.StatusCode);
        const string actionScope = "demo.actions.invoke";
        using var addScope = await bootstrap.PostAsJsonAsync($"{realmPath}/client-scopes", new {
            name = actionScope, protocol = "openid-connect", attributes = new Dictionary<string,string> { ["include.in.token.scope"] = "true" }
        });
        Assert.Equal(HttpStatusCode.Created, addScope.StatusCode);
        var actionScopeId = addScope.Headers.Location!.Segments.Last();
        using var attachAction = await bootstrap.PutAsync($"{probePath}/default-client-scopes/{actionScopeId}", null);
        Assert.Equal(HttpStatusCode.NoContent, attachAction.StatusCode);
        using var issuedProbe = await Token(probeId, probeSecret);
        Assert.Equal(HttpStatusCode.OK, issuedProbe.StatusCode);
        using var grant = JsonDocument.Parse(await issuedProbe.Content.ReadAsByteArrayAsync());
        var accessToken = grant.RootElement.GetProperty("access_token").GetString()!;
        var jwt = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().ReadJsonWebToken(accessToken);
        using var check = new HttpRequestMessage(HttpMethod.Post, $"realms/{realm}/protocol/openid-connect/token/introspect");
        check.Content = new FormUrlEncodedContent(new Dictionary<string,string> {
            ["token"] = accessToken, ["client_id"] = expectedAudience, ["client_secret"] = introspectorSecret
        });
        using var checkedToken = await oidc.SendAsync(check);
        Assert.Equal(HttpStatusCode.OK, checkedToken.StatusCode);
        using var introspection = JsonDocument.Parse(await checkedToken.Content.ReadAsByteArrayAsync());
        Assert.True(introspection.RootElement.GetProperty("active").GetBoolean());
        Assert.Equal(probeId, introspection.RootElement.GetProperty("client_id").GetString());
        Assert.Equal(probeId, introspection.RootElement.GetProperty("azp").GetString());
        Assert.Equal(probeId, jwt.GetClaim("azp").Value);
        Assert.Equal(new[] { expectedAudience }, jwt.Audiences.ToArray());
        Assert.Equal(actionScope, jwt.GetClaim("scope").Value);
        using var pinned = KeycloakClientProvision.CreateLoopbackFixture(issuer.Endpoint, pin);
        var nativeSecret = RandomNumberGenerator.GetBytes(32);
        try
        {
            var installation = Guid.NewGuid();
            var generation = Guid.NewGuid();
            var operation = Guid.NewGuid();
            var native = await pinned.CreateDisabledAsync(token, realm, installation, generation, operation,
                expectedAudience, "module-gate", [actionScope], nativeSecret, correlation, default);
            Assert.NotNull(native);
            Assert.True(await pinned.ReconcileDisabledAsync(token, realm, installation, generation, operation,
                expectedAudience, "module-gate", [actionScope], nativeSecret, correlation, default));
            var gateSecret=System.Text.Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N"));
            try
            {
                const string gate="module-gate";
                using var gateAccount=await bootstrap.PostAsJsonAsync(realmPath+"/clients",new {
                    clientId=gate,secret=System.Text.Encoding.UTF8.GetString(gateSecret),publicClient=false,enabled=true,
                    serviceAccountsEnabled=false,standardFlowEnabled=false,directAccessGrantsEnabled=false,fullScopeAllowed=false
                });
                Assert.Equal(HttpStatusCode.Created,gateAccount.StatusCode);
                var encoded=System.Buffers.Text.Base64Url.EncodeToString(nativeSecret);
                using var disabledGrant=await Token(native.ClientId,encoded);
                Assert.NotEqual(HttpStatusCode.OK,disabledGrant.StatusCode);
                using var testOnlyEnable=await bootstrap.PutAsJsonAsync(realmPath+"/clients/"+operation.ToString("D"),new {enabled=true});
                Assert.Equal(HttpStatusCode.NoContent,testOnlyEnable.StatusCode);
                using var nativeGrant=await Token(native.ClientId,encoded);
                Assert.Equal(HttpStatusCode.OK,nativeGrant.StatusCode);
                using var parsed=JsonDocument.Parse(await nativeGrant.Content.ReadAsByteArrayAsync());
                var presented=parsed.RootElement.GetProperty("access_token").GetString()!;
                await KeycloakObservationHttps.RunAsync(issuer.Endpoint,realm,async (keys,live)=>
                {
                    Task Observe(string candidate,Guid expectedGeneration,string[] expectedScopes) =>
                        Platform.Api.Integration.PreparedIssuerTokenObservation.ObserveAsync(installation,expectedGeneration,
                            "https://issuer.example/realms/"+realm,expectedAudience,gate,expectedScopes,candidate,keys,live,gateSecret,correlation,default);
                    await Observe(presented,generation,[actionScope]);
                    foreach (var invalid in new Func<Task>[] { ()=>Observe(accessToken,generation,[actionScope]),
                        ()=>Observe(presented,Guid.NewGuid(),[actionScope]),()=>Observe(presented,generation,[]) })
                    {
                        var rejection=await Assert.ThrowsAsync<BootstrapProcessingException>(invalid);
                        Assert.Equal("INSTALL_ISSUER_OBSERVATION_DENIED",rejection.Reason);
                        Assert.Equal(correlation,rejection.CorrelationId);
                    }
                    // A valid issuer-signed token for this exact client with one extra audience must fail.
                    var mappers=realmPath+"/clients/"+operation.ToString("D")+"/protocol-mappers/models";
                    using var addAudience=await bootstrap.PostAsJsonAsync(mappers,new {name="extra-observation-audience",protocol="openid-connect",
                        protocolMapper="oidc-audience-mapper",config=new Dictionary<string,string> {
                            ["included.custom.audience"]="https://extra.example",["access.token.claim"]="true",["introspection.token.claim"]="true" }});
                    Assert.Equal(HttpStatusCode.Created,addAudience.StatusCode);
                    using var extraGrant=await Token(native.ClientId,encoded);
                    Assert.Equal(HttpStatusCode.OK,extraGrant.StatusCode);
                    using var extra=JsonDocument.Parse(await extraGrant.Content.ReadAsByteArrayAsync());
                    var expanded=extra.RootElement.GetProperty("access_token").GetString()!;
                    var expandedJwt=reader.ReadJsonWebToken(expanded);
                    Assert.Equal(native.ClientId,expandedJwt.GetClaim("azp").Value);
                    Assert.Contains("https://extra.example",expandedJwt.Audiences);
                    var tooBroad=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Observe(expanded,generation,[actionScope]));
                    Assert.Equal("INSTALL_ISSUER_OBSERVATION_DENIED",tooBroad.Reason);
                    using var removeAudience=await bootstrap.DeleteAsync(mappers+"/"+addAudience.Headers.Location!.Segments.Last());
                    Assert.Equal(HttpStatusCode.NoContent,removeAudience.StatusCode);
                    using var revoke=await oidc.PostAsync($"realms/{realm}/protocol/openid-connect/revoke",new FormUrlEncodedContent(
                        new Dictionary<string,string>{{"token",presented},{"client_id",native.ClientId},{"client_secret",encoded},{"token_type_hint","access_token"}}));
                    Assert.Equal(HttpStatusCode.OK,revoke.StatusCode);
                    using var inactive=await oidc.PostAsync($"realms/{realm}/protocol/openid-connect/token/introspect",new FormUrlEncodedContent(
                        new Dictionary<string,string>{{"token",presented},{"client_id",gate},{"client_secret",System.Text.Encoding.UTF8.GetString(gateSecret)}}));
                    Assert.Equal(HttpStatusCode.OK,inactive.StatusCode);
                    using var sampled=JsonDocument.Parse(await inactive.Content.ReadAsByteArrayAsync());
                    Assert.False(sampled.RootElement.GetProperty("active").GetBoolean());
                    using var trusted=await keys.FetchAsync(correlation,default);
                    Assert.NotNull(await Platform.Api.Integration.IntegrationActionTokenValidator.ValidateAsync(presented,
                        "https://issuer.example/realms/"+realm,expectedAudience,trusted.Keys,["RS256"],true));
                    var revoked=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Observe(presented,generation,[actionScope]));
                    Assert.Equal("INSTALL_ISSUER_OBSERVATION_DENIED",revoked.Reason);
                });
            }
            finally { CryptographicOperations.ZeroMemory(gateSecret); }
            var wrongRealm = await Assert.ThrowsAsync<KeycloakClientProvisionException>(() =>
                pinned.CreateDisabledAsync(token, "fixture", installation, generation, Guid.NewGuid(),
                    expectedAudience, "module-gate", [actionScope], nativeSecret, correlation, default));
            Assert.Equal("INSTALL_ISSUER_CONFIGURATION_INVALID", wrongRealm.Reason);
        }
        finally { CryptographicOperations.ZeroMemory(nativeSecret); }
        var keySet = new Microsoft.IdentityModel.Tokens.JsonWebKeySet(await oidc.GetStringAsync($"realms/{realm}/protocol/openid-connect/certs"));
        var jwk = keySet.Keys.Single(key => key.Kid == jwt.Kid && key.Kty == "RSA" && key.Use == "sig");
        var publicKey = new Microsoft.IdentityModel.Tokens.RsaSecurityKey(new RSAParameters {
            Modulus = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(jwk.N),
            Exponent = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(jwk.E)
        }) { KeyId = jwk.Kid };
        var verified = await Platform.Api.Integration.IntegrationActionTokenValidator.ValidateAsync(accessToken,
            $"https://issuer.example/realms/{realm}", expectedAudience, [publicKey], ["RS256"], requireAuthorizedParty: true);
        Assert.NotNull(verified);
        Assert.True(Platform.Api.Integration.IntegrationIntrospectionVerifier.Matches(
            await checkedToken.Content.ReadAsByteArrayAsync(), verified));
        var mismatched = System.Text.Json.Nodes.JsonNode.Parse(introspection.RootElement.GetRawText())!;
        mismatched["aud"]=new System.Text.Json.Nodes.JsonArray(expectedAudience,"extra");
        Assert.False(Platform.Api.Integration.IntegrationIntrospectionVerifier.Matches(
            System.Text.Encoding.UTF8.GetBytes(mismatched.ToJsonString()),verified));
        mismatched=System.Text.Json.Nodes.JsonNode.Parse(introspection.RootElement.GetRawText())!;
        mismatched["azp"] = "fixture-other-client";
        Assert.False(Platform.Api.Integration.IntegrationIntrospectionVerifier.Matches(
            System.Text.Encoding.UTF8.GetBytes(mismatched.ToJsonString()), verified));
        Assert.True(jwt.TryGetClaim("client_id", out var nativeClient) && nativeClient.Value == probeId,
            "Access token did not contain the native client_id required by the existing receiver contract.");

    }
}
