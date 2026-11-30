using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Integration.Fixtures;

// Local issuer only. Secrets and token bytes never enter test diagnostics.
internal sealed class KeycloakGateFixture : IAsyncDisposable
{
    internal const string Issuer="https://issuer.example/realms/fixture";
    internal const string ClientId="fixture-action-client";
    internal const string GateClientId="fixture-crm-gate";
    private IContainer? container;
    private HttpClient? client;
    private readonly string adminPassword=Guid.NewGuid().ToString("N"),clientSecret=Guid.NewGuid().ToString("N");
    internal string GateSecret { get; }=Guid.NewGuid().ToString("N");
    internal string Token { get; private set; }="";
    internal string KeyId { get; private set; }="";
    internal string AdminToken { get; private set; }="";
    internal Uri Endpoint => client?.BaseAddress ?? throw new InvalidOperationException();
    internal RSA PublicKey { get; }=RSA.Create();

    internal Task SetPausedAsync(bool paused,CancellationToken ct)
    {
        var running=container ?? throw new InvalidOperationException();
        return paused ? running.PauseAsync(ct) : running.UnpauseAsync(ct);
    }

    internal async Task StartAsync(string audience,CancellationToken ct)
    {
        var image=ContainerImages.Pins["KEYCLOAK_IMAGE"];
        var builder=new ContainerBuilder(image).WithPortBinding(8080,true)
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME","fixture-admin")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD",adminPassword)
            .WithEnvironment("JAVA_OPTS_KC_HEAP","-Xms64m -Xmx512m")
            .WithCommand("start-dev","--http-enabled=true","--hostname=https://issuer.example")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(8080));
        if (Environment.GetEnvironmentVariable("CI_RESOURCE_OWNER") is { } owner) builder=builder.WithLabel("io.crm-centric.ci-owner",owner);
        container=builder.Build(); await container.StartAsync(ct);
        client=new HttpClient(new SocketsHttpHandler { UseProxy=false,AllowAutoRedirect=false }) { BaseAddress=new Uri($"http://127.0.0.1:{container.GetMappedPublicPort(8080)}/") };
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(100));
        while (true)
        {
            try { using var result=await client.GetAsync("realms/master/.well-known/openid-configuration",timeout.Token); if (result.IsSuccessStatusCode) break; }
            catch (HttpRequestException) when (!timeout.IsCancellationRequested) { }
            await Task.Delay(250,timeout.Token);
        }
        using var login=await client.PostAsync("realms/master/protocol/openid-connect/token",new FormUrlEncodedContent(new Dictionary<string,string> {
            ["grant_type"]="password",["client_id"]="admin-cli",["username"]="fixture-admin",["password"]=adminPassword }),ct);
        if (!login.IsSuccessStatusCode) throw new InvalidOperationException("KEYCLOAK_FIXTURE_ADMIN_UNAVAILABLE");
        using var loginJson=JsonDocument.Parse(await login.Content.ReadAsByteArrayAsync(ct));
        AdminToken=loginJson.RootElement.GetProperty("access_token").GetString()!;
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",AdminToken);
        using (var realm=await client.PostAsJsonAsync("admin/realms",new { realm="fixture",enabled=true,sslRequired="none" },ct))
            if (realm.StatusCode!=HttpStatusCode.Created) throw new InvalidOperationException("KEYCLOAK_FIXTURE_REALM_FAILED");
        using (var gate=await client.PostAsJsonAsync("admin/realms/fixture/clients",new { clientId=GateClientId,secret=GateSecret,enabled=true,protocol="openid-connect",publicClient=false,serviceAccountsEnabled=false,standardFlowEnabled=false,directAccessGrantsEnabled=false },ct))
            if (gate.StatusCode!=HttpStatusCode.Created) throw new InvalidOperationException("KEYCLOAK_FIXTURE_GATE_FAILED");
        using var create=await client.PostAsJsonAsync("admin/realms/fixture/clients",new {
            clientId=ClientId,secret=clientSecret,enabled=true,protocol="openid-connect",publicClient=false,serviceAccountsEnabled=true,standardFlowEnabled=false,directAccessGrantsEnabled=false,
            protocolMappers=new object[] {
                new { name="client-identity",protocol="openid-connect",protocolMapper="oidc-hardcoded-claim-mapper",consentRequired=false,config=new Dictionary<string,string> { ["claim.name"]="client_id",["claim.value"]=ClientId,["jsonType.label"]="String",["access.token.claim"]="true",["id.token.claim"]="false",["userinfo.token.claim"]="false",["introspection.token.claim"]="true" } },
                new { name="receiver-audience",protocol="openid-connect",protocolMapper="oidc-audience-mapper",consentRequired=false,config=new Dictionary<string,string> { ["included.custom.audience"]=audience,["access.token.claim"]="true",["id.token.claim"]="false" } },
                new { name="gate-audience",protocol="openid-connect",protocolMapper="oidc-audience-mapper",consentRequired=false,config=new Dictionary<string,string> { ["included.custom.audience"]=GateClientId,["access.token.claim"]="true",["id.token.claim"]="false" } }
            }
        },ct);
        if (create.StatusCode!=HttpStatusCode.Created) throw new InvalidOperationException("KEYCLOAK_FIXTURE_CLIENT_FAILED");
        var uuid=create.Headers.Location?.Segments.Last() ?? throw new InvalidOperationException("KEYCLOAK_FIXTURE_CLIENT_FAILED");
        using (var scope=await client.PostAsJsonAsync("admin/realms/fixture/client-scopes",new { name="demo.actions.invoke",protocol="openid-connect",attributes=new Dictionary<string,string> { ["include.in.token.scope"]="true" } },ct))
            if (scope.StatusCode!=HttpStatusCode.Created) throw new InvalidOperationException("KEYCLOAK_FIXTURE_SCOPE_FAILED");
        using var scopeList=JsonDocument.Parse(await client.GetByteArrayAsync("admin/realms/fixture/client-scopes",ct));
        var scopeId=scopeList.RootElement.EnumerateArray().Single(item => item.GetProperty("name").GetString()=="demo.actions.invoke").GetProperty("id").GetString();
        using (var bind=await client.PutAsync($"admin/realms/fixture/clients/{uuid}/default-client-scopes/{scopeId}",null,ct))
            if (!bind.IsSuccessStatusCode) throw new InvalidOperationException("KEYCLOAK_FIXTURE_SCOPE_FAILED");
        using var request=new HttpRequestMessage(HttpMethod.Post,"realms/fixture/protocol/openid-connect/token") { Content=new FormUrlEncodedContent(new Dictionary<string,string> {
            ["grant_type"]="client_credentials",["client_id"]=ClientId,["client_secret"]=clientSecret }) };
        using var response=await client.SendAsync(request,ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("KEYCLOAK_FIXTURE_TOKEN_FAILED");
        using var token=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct)); Token=token.RootElement.GetProperty("access_token").GetString()!;
        var jwt=new JsonWebTokenHandler().ReadJsonWebToken(Token); KeyId=jwt.Kid;
        using var jwks=JsonDocument.Parse(await client.GetByteArrayAsync("realms/fixture/protocol/openid-connect/certs",ct));
        var key=jwks.RootElement.GetProperty("keys").EnumerateArray().Single(item => item.GetProperty("kid").GetString()==KeyId);
        PublicKey.ImportParameters(new RSAParameters { Modulus=Base64UrlEncoder.DecodeBytes(key.GetProperty("n").GetString()!),Exponent=Base64UrlEncoder.DecodeBytes(key.GetProperty("e").GetString()!) });
    }

    internal async Task<(string Token,Guid ScopeId)> CreateModuleAuthorityAsync(string realm,string actionScope,CancellationToken ct,string? additionalScope=null)
    {
        var admin=client!;
        using var createdRealm=await admin.PostAsJsonAsync("admin/realms",new { realm,enabled=true,sslRequired="none",
            attributes=new Dictionary<string,string>{["allowedProtocolMapperTypesForClientAdministrators"]="oidc-audience-mapper"} },ct);
        createdRealm.EnsureSuccessStatusCode();
        var path=$"admin/realms/{realm}";
        const string id="module-authority";
        var secret=Guid.NewGuid().ToString("N");
        using var authority=await admin.PostAsJsonAsync(path+"/clients",new { clientId=id,secret,enabled=true,publicClient=false,
            serviceAccountsEnabled=true,standardFlowEnabled=false,directAccessGrantsEnabled=false,fullScopeAllowed=true },ct);
        authority.EnsureSuccessStatusCode();
        var uuid=authority.Headers.Location!.Segments.Last();
        using var account=JsonDocument.Parse(await admin.GetByteArrayAsync($"{path}/clients/{uuid}/service-account-user",ct));
        using var management=JsonDocument.Parse(await admin.GetByteArrayAsync(path+"/clients?clientId=realm-management",ct));
        var managementUuid=management.RootElement.EnumerateArray().Single().GetProperty("id").GetString();
        using var role=JsonDocument.Parse(await admin.GetByteArrayAsync($"{path}/clients/{managementUuid}/roles/manage-clients",ct));
        using var grant=await admin.PostAsJsonAsync($"{path}/users/{account.RootElement.GetProperty("id").GetString()}/role-mappings/clients/{managementUuid}",new[]{role.RootElement},ct);
        grant.EnsureSuccessStatusCode();
        using var scopes=JsonDocument.Parse(await admin.GetByteArrayAsync(path+"/client-scopes",ct));
        Guid Scope(string name) => scopes.RootElement.EnumerateArray().Single(item=>item.GetProperty("name").GetString()==name).GetProperty("id").GetGuid();
        using var bind=await admin.PutAsync($"{path}/clients/{uuid}/default-client-scopes/{Scope("kc-admin-api"):D}",null,ct);
        bind.EnsureSuccessStatusCode();
        foreach (var scope in additionalScope is null ? new[] { actionScope } : new[] { actionScope,additionalScope })
        {
            using var businessScope=await admin.PostAsJsonAsync(path+"/client-scopes",new { name=scope,protocol="openid-connect",
                attributes=new Dictionary<string,string>{["include.in.token.scope"]="true"} },ct);
            businessScope.EnsureSuccessStatusCode();
        }
        using var login=new HttpClient { BaseAddress=Endpoint };
        using var issued=await login.PostAsync($"realms/{realm}/protocol/openid-connect/token",new FormUrlEncodedContent(new Dictionary<string,string> {
            ["grant_type"]="client_credentials",["client_id"]=id,["client_secret"]=secret }),ct);
        issued.EnsureSuccessStatusCode();
        using var body=JsonDocument.Parse(await issued.Content.ReadAsByteArrayAsync(ct));
        return (body.RootElement.GetProperty("access_token").GetString()!,Scope("service_account"));
    }

    internal async Task<HttpResponseMessage> IntrospectAsync(byte[] body,string? authorization,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,"realms/fixture/protocol/openid-connect/token/introspect");
        request.Content=new ByteArrayContent(body); request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization",authorization);
        return await client!.SendAsync(request,ct);
    }

    internal async Task RevokeAsync(CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,"realms/fixture/protocol/openid-connect/revoke");
        request.Headers.Authorization=new AuthenticationHeaderValue("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(ClientId+":"+clientSecret)));
        request.Content=new FormUrlEncodedContent(new Dictionary<string,string> { ["token"]=Token,["token_type_hint"]="access_token" });
        using var response=await client!.SendAsync(request,ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("KEYCLOAK_FIXTURE_REVOKE_FAILED");
    }

    internal async Task RevokeFixtureClientTokenAsync(string id,string secret,string token,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,"realms/fixture/protocol/openid-connect/revoke");
        request.Headers.Authorization=new AuthenticationHeaderValue("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(id+":"+secret)));
        request.Content=new FormUrlEncodedContent(new Dictionary<string,string> { ["token"]=token,["token_type_hint"]="access_token" });
        using var response=await client!.SendAsync(request,ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("KEYCLOAK_FIXTURE_REVOKE_FAILED");
    }

    internal async Task<HttpStatusCode> TryClientTokenAsync(string id,string secret,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,"realms/fixture/protocol/openid-connect/token") { Content=new FormUrlEncodedContent(new Dictionary<string,string> {
            ["grant_type"]="client_credentials",["client_id"]=id,["client_secret"]=secret }) };
        using var response=await client!.SendAsync(request,ct); return response.StatusCode;
    }

    internal async Task EnableFixtureClientAsync(Guid id,CancellationToken ct)
    {
        using var response=await client!.PutAsJsonAsync($"admin/realms/fixture/clients/{id:D}",new { enabled=true },ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("KEYCLOAK_FIXTURE_ENABLE_FAILED");
    }

    internal async Task SetFixtureClientFullScopeAsync(Guid id,bool allowed,CancellationToken ct)
    {
        using var response=await client!.PutAsJsonAsync($"admin/realms/fixture/clients/{id:D}",new { fullScopeAllowed=allowed },ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("KEYCLOAK_FIXTURE_UPDATE_FAILED");
    }

    internal async Task SetFixtureClientLifetimeAsync(Guid id,int seconds,CancellationToken ct)
    {
        using var response=await client!.PutAsJsonAsync($"admin/realms/fixture/clients/{id:D}",new { attributes=new Dictionary<string,string> { ["access.token.lifespan"]=seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) } },ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("KEYCLOAK_FIXTURE_UPDATE_FAILED");
    }

    internal async Task CreateFixtureScopeAsync(string name,CancellationToken ct)
    {
        using var response=await client!.PostAsJsonAsync("admin/realms/fixture/client-scopes",new { name,protocol="openid-connect",attributes=new Dictionary<string,string> { ["include.in.token.scope"]="true" } },ct);
        if (response.StatusCode!=HttpStatusCode.Created) throw new InvalidOperationException("KEYCLOAK_FIXTURE_SCOPE_FAILED");
    }

    internal async Task<string> IssueFixtureClientTokenAsync(string id,string secret,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,"realms/fixture/protocol/openid-connect/token") { Content=new FormUrlEncodedContent(new Dictionary<string,string> {
            ["grant_type"]="client_credentials",["client_id"]=id,["client_secret"]=secret }) };
        using var response=await client!.SendAsync(request,ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("KEYCLOAK_FIXTURE_TOKEN_FAILED");
        using var json=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct)); return json.RootElement.GetProperty("access_token").GetString()!;
    }


    public async ValueTask DisposeAsync() { client?.Dispose(); PublicKey.Dispose(); if (container is not null) await container.DisposeAsync(); }
}
