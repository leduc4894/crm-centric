using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Integration.Fixtures;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Integration;

// A representative issuance check cannot attest issuer-wide purpose or key policy.
public sealed class InstallationBrowserIssuerTests
{
    private const string Realm="installation-profile";
    private const string Issuer="https://issuer.example/realms/"+Realm;
    private const string Client="crm-web-demo";
    private const string Scope="integrations.install";
    private const string Callback="https://crmdemo.ducinvest.com/auth/callback";

    [Fact]
    public async Task Browser_pkce_separates_access_and_id_and_requests_only_assigned_optional_scope()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct=timeout.Token;
        await using var keycloak=new KeycloakGateFixture();
        await keycloak.StartAsync("crm-api",ct);
        using var admin=new HttpClient { BaseAddress=keycloak.Endpoint };
        admin.DefaultRequestHeaders.Authorization=new("Bearer",keycloak.AdminToken);
        var directory=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../infra/stage"));
        var realm=JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(directory,"crm-demo-realm.json"),ct))!.AsObject();
        realm["realm"]=Realm;
        var browser=realm["clients"]!.AsArray().Single(c=>c!["clientId"]!.GetValue<string>()==Client)!;
        var audienceMapper=browser["protocolMappers"]!.AsArray().Single(m=>m!["name"]!.GetValue<string>()=="crm-api-audience")!;
        audienceMapper["config"]!["id.token.claim"]="true";
        realm["sslRequired"]="none";
        var password=Guid.NewGuid().ToString("N");
        var users=new JsonArray();
        foreach (var name in new[]{"permitted","ordinary"})
            users.Add(JsonSerializer.SerializeToNode(new {username=name,firstName="Fixture",lastName="Test",email=name+"@example.invalid",
                emailVerified=true,enabled=true,credentials=new[]{new {type="password",value=password,temporary=false}}}));
        realm["users"]=users;
        var introspectionSecret=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        realm["clients"]!.AsArray().Add(JsonSerializer.SerializeToNode(new {
            clientId="crm-api",protocol="openid-connect",publicClient=false,secret=introspectionSecret,
            standardFlowEnabled=false,directAccessGrantsEnabled=false,serviceAccountsEnabled=false }));
        using var created=await admin.PostAsJsonAsync("admin/realms",realm,ct);
        Assert.Equal(HttpStatusCode.Created,created.StatusCode);

        var path="admin/realms/"+Realm;
        using var clients=JsonDocument.Parse(await admin.GetByteArrayAsync(path+"/clients?clientId="+Client,ct));
        var clientId=clients.RootElement.EnumerateArray().Single().GetProperty("id").GetString();
        var scopeResponse=await admin.PostAsJsonAsync(path+"/client-scopes",new {name=Scope,protocol="openid-connect",
            attributes=new Dictionary<string,string>{{"include.in.token.scope","true"}}},ct);
        using (scopeResponse) Assert.Equal(HttpStatusCode.Created,scopeResponse.StatusCode);
        using var scopes=JsonDocument.Parse(await admin.GetByteArrayAsync(path+"/client-scopes",ct));
        var scopeId=scopes.RootElement.EnumerateArray().Single(s=>s.GetProperty("name").GetString()==Scope).GetProperty("id").GetString();
        var attach=path+"/clients/"+clientId+"/optional-client-scopes/"+scopeId;
        using var attached=await admin.PutAsync(attach,null,ct);
        Assert.True(attached.IsSuccessStatusCode);
        var ordinary=await IssueAsync(keycloak.Endpoint,"ordinary",password,false,ct);
        Assert.False(ordinary.InstallScope);
        var explicitRequest=await IssueAsync(keycloak.Endpoint,"permitted",password,true,ct);
        Assert.True(explicitRequest.InstallScope);

        // Constrain even explicit requests to selected identities. This issuer-side role
        // is independent of tenant owner/admin authority enforced inside CRM.
        const string roleName="fixture-install-requester";
        using var createRole=await admin.PostAsJsonAsync(path+"/roles",new {name=roleName},ct);
        Assert.Equal(HttpStatusCode.Created,createRole.StatusCode);
        var role=JsonNode.Parse(await admin.GetByteArrayAsync(path+"/roles/"+roleName,ct))!.AsObject();
        var mapping=new[]{new {id=role["id"]!.GetValue<string>(),name=roleName}};
        using var mapped=await admin.PostAsJsonAsync(path+"/client-scopes/"+scopeId+"/scope-mappings/realm",mapping,ct);
        Assert.True(mapped.IsSuccessStatusCode);
        using var selected=JsonDocument.Parse(await admin.GetByteArrayAsync(path+"/users?exact=true&username=permitted",ct));
        var userId=selected.RootElement.EnumerateArray().Single().GetProperty("id").GetString();
        using var roleGrant=await admin.PostAsJsonAsync(path+"/users/"+userId+"/role-mappings/realm",mapping,ct);
        Assert.True(roleGrant.IsSuccessStatusCode);
        Assert.False((await IssueAsync(keycloak.Endpoint,"ordinary",password,true,ct)).InstallScope);
        Assert.True((await IssueAsync(keycloak.Endpoint,"permitted",password,true,ct)).InstallScope);
        using var remove=new HttpRequestMessage(HttpMethod.Delete,path+"/users/"+userId+"/role-mappings/realm") {Content=JsonContent.Create(mapping)};
        using var removed=await admin.SendAsync(remove,ct);
        Assert.True(removed.IsSuccessStatusCode);
        Assert.False((await IssueAsync(keycloak.Endpoint,"permitted",password,true,ct,async tokens =>
        {
            async Task<bool> ActiveAsync(string field)
            {
                using var request=new FormUrlEncodedContent(new Dictionary<string,string>{
                    {"client_id","crm-api"},{"client_secret",introspectionSecret},{"token",tokens.GetProperty(field).GetString()!}});
                using var introspection=new HttpClient {BaseAddress=keycloak.Endpoint};
                using var response=await introspection.PostAsync("realms/"+Realm+"/protocol/openid-connect/token/introspect",request,ct);
                Assert.Equal(HttpStatusCode.OK,response.StatusCode);
                using var info=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                return info.RootElement.GetProperty("active").GetBoolean();
            }
            Assert.True(await ActiveAsync("access_token"));
            // Current activity also covers this native ID token with the overlapping audience.
            Assert.True(await ActiveAsync("id_token"));
            using var logout=await admin.PostAsync(path+"/users/"+userId+"/logout",null,ct);
            Assert.True(logout.IsSuccessStatusCode);
            Assert.False(await ActiveAsync("access_token"));
        })).InstallScope);
    }

    [Fact]
    public async Task Membership_authority_exchange_preserves_browser_subject_and_narrows_audience()
    {
        const string authority = "membership-authority";
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        await using var keycloak = new KeycloakGateFixture();
        await keycloak.StartAsync("crm-api",ct);
        using var admin = new HttpClient { BaseAddress=keycloak.Endpoint };
        admin.DefaultRequestHeaders.Authorization=new("Bearer",keycloak.AdminToken);
        var realm = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(ContainerImages.Root,"infra/stage/crm-demo-realm.json"),ct))!.AsObject();
        realm["realm"]=Realm;
        realm["sslRequired"]="none";
        var browser = realm["clients"]!.AsArray().Single(c=>c!["clientId"]!.GetValue<string>()==Client)!;
        browser["protocolMappers"]!.AsArray().Single(m=>m!["name"]!.GetValue<string>()=="crm-api-audience")!["config"]!["id.token.claim"]="true";
        var password = Guid.NewGuid().ToString("N");
        realm["users"]=JsonSerializer.SerializeToNode(new[]{new {username="fixture",firstName="Test",lastName="User",
            email="test@example.invalid",emailVerified=true,enabled=true,credentials=new[]{new {type="password",value=password,temporary=false}}}});
        var secret = Guid.NewGuid().ToString("N");
        var authoritySecret=Guid.NewGuid().ToString("N");
        var profiles = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(ContainerImages.Root,
            "infra/recovery/membership-authority-clients.json"),ct))!.AsArray();
        foreach (var profile in profiles)
        {
            var client = profile!.DeepClone();
            client["secret"]=client["clientId"]!.GetValue<string>()=="crm-api" ? secret : authoritySecret;
            realm["clients"]!.AsArray().Add(client);
        }
        const string peer = "fixture-peer";
        var peerSecret = Guid.NewGuid().ToString("N");
        var peerProfile = profiles.Single(c=>c!["clientId"]!.GetValue<string>()=="crm-api")!.DeepClone();
        peerProfile["clientId"]=peer;
        peerProfile["secret"]=peerSecret;
        peerProfile["serviceAccountsEnabled"]=true;
        realm["clients"]!.AsArray().Add(peerProfile);
        using var created = await admin.PostAsJsonAsync("admin/realms",realm,ct);
        Assert.Equal(HttpStatusCode.Created,created.StatusCode);
        using var issuer = new HttpClient { BaseAddress=keycloak.Endpoint };
        var oidc = "realms/"+Realm+"/protocol/openid-connect/";
        var keys = new JsonWebKeySet(await issuer.GetStringAsync(oidc+"certs",ct)).GetSigningKeys();
        foreach (var name in new[]{"crm-api",authority})
        {
            using var list=JsonDocument.Parse(await admin.GetByteArrayAsync($"admin/realms/{Realm}/clients?clientId={name}",ct));
            var effective=Assert.Single(list.RootElement.EnumerateArray());
            Assert.False(effective.GetProperty("fullScopeAllowed").GetBoolean());
            var path=$"admin/realms/{Realm}/clients/{effective.GetProperty("id").GetString()}";
            using var mappings=JsonDocument.Parse(await admin.GetByteArrayAsync(path+"/scope-mappings",ct));
            Assert.False(mappings.RootElement.TryGetProperty("realmMappings",out var realmMappings) && realmMappings.GetArrayLength()>0);
            Assert.False(mappings.RootElement.TryGetProperty("clientMappings",out var clientMappings) && clientMappings.EnumerateObject().Any());
            foreach (var kind in new[]{"default","optional"})
            {
                using var scopes=JsonDocument.Parse(await admin.GetByteArrayAsync($"{path}/{kind}-client-scopes",ct));
                var expected=kind=="default" && name=="crm-api" ? new[]{"basic"} : Array.Empty<string>();
                Assert.Equal(expected,scopes.RootElement.EnumerateArray().Select(scope=>scope.GetProperty("name").GetString()).ToArray());
            }
        }
        using var fixtureUsers=JsonDocument.Parse(await admin.GetByteArrayAsync($"admin/realms/{Realm}/users?exact=true&username=fixture",ct));
        var actor=Assert.Single(fixtureUsers.RootElement.EnumerateArray()).GetProperty("id").GetString()!;
        await using var publication=new MembershipPublicationFixture();
        await publication.InitializeAsync(Issuer,actor);
        await IssueAsync(keycloak.Endpoint,"fixture",password,false,ct,async tokens =>
        {
            async Task<HttpResponseMessage> Exchange(string token,string audience,string credential,string requester="crm-api") =>
                await issuer.PostAsync(oidc+"token",new FormUrlEncodedContent(new Dictionary<string,string> {
                    ["grant_type"]="urn:ietf:params:oauth:grant-type:token-exchange",
                    ["subject_token_type"]="urn:ietf:params:oauth:token-type:access_token",["subject_token"]=token,
                    ["requested_token_type"]="urn:ietf:params:oauth:token-type:access_token",["audience"]=audience,
                    ["client_id"]=requester,["client_secret"]=credential
                }),ct);
            var original=tokens.GetProperty("access_token").GetString()!;
            using var wrongRequester=await Exchange(original,authority,peerSecret,peer);
            Assert.InRange((int)wrongRequester.StatusCode,400,499);
            using var machine=await issuer.PostAsync(oidc+"token",new FormUrlEncodedContent(new Dictionary<string,string>{
                ["client_id"]=peer,["client_secret"]=peerSecret,["grant_type"]="client_credentials"}),ct);
            Assert.Equal(HttpStatusCode.OK,machine.StatusCode);
            using var machineGrant=JsonDocument.Parse(await machine.Content.ReadAsByteArrayAsync(ct));
            var machineToken=machineGrant.RootElement.GetProperty("access_token").GetString()!;
            var machineValidation=await new JsonWebTokenHandler().ValidateTokenAsync(machineToken,new TokenValidationParameters {
                ValidateIssuer=true,ValidIssuer=Issuer,ValidateAudience=true,ValidAudience=authority,
                ValidateIssuerSigningKey=true,IssuerSigningKeys=keys,ValidAlgorithms=[SecurityAlgorithms.RsaSha256],
                RequireSignedTokens=true,RequireExpirationTime=true,ValidateLifetime=true,ClockSkew=TimeSpan.Zero});
            Assert.True(machineValidation.IsValid);
            var machineJwt=(JsonWebToken)machineValidation.SecurityToken;
            Assert.Equal(peer,machineJwt.GetClaim("azp").Value);
            Assert.Equal("Bearer",machineJwt.GetClaim("typ").Value);
            Assert.Contains(authority,machineJwt.Audiences);
            Assert.DoesNotContain("crm-api",machineJwt.Audiences);
            using var missingSourceAudience=await Exchange(machineToken,authority,secret);
            Assert.InRange((int)missingSourceAudience.StatusCode,400,499);
            using var deniedSecret=await Exchange(original,authority,Guid.NewGuid().ToString("N"));
            Assert.False(deniedSecret.IsSuccessStatusCode);
            using var deniedAudience=await Exchange(original,peer,secret);
            Assert.InRange((int)deniedAudience.StatusCode,400,499);
            using var deniedIdentity=await Exchange(tokens.GetProperty("id_token").GetString()!,authority,secret);
            Assert.False(deniedIdentity.IsSuccessStatusCode);
            using var result=await Exchange(original,authority,secret);
            Assert.Equal(HttpStatusCode.OK,result.StatusCode);
            using var envelope=JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync(ct));
            Assert.False(envelope.RootElement.TryGetProperty("refresh_token",out _));
            var handler=new JsonWebTokenHandler();
            var verified=await handler.ValidateTokenAsync(envelope.RootElement.GetProperty("access_token").GetString(),new TokenValidationParameters {
                ValidateIssuer=true,ValidIssuer=Issuer,ValidateAudience=true,ValidAudience=authority,
                ValidateIssuerSigningKey=true,IssuerSigningKeys=keys,ValidAlgorithms=[SecurityAlgorithms.RsaSha256],
                RequireSignedTokens=true,RequireExpirationTime=true,ValidateLifetime=true,ClockSkew=TimeSpan.Zero});
            Assert.True(verified.IsValid);
            var exchanged=(JsonWebToken)verified.SecurityToken;
            var source=handler.ReadJsonWebToken(original); // IssueAsync verified this exact source token.
            Assert.Equal(new[]{authority},exchanged.Audiences.ToArray());
            foreach (var name in new[]{"realm_access","resource_access","roles"})
                Assert.False(exchanged.TryGetClaim(name,out _));
            Assert.All(exchanged.GetClaim("scope").Value.Split(' ',StringSplitOptions.RemoveEmptyEntries),
                scope=>Assert.Equal("openid",scope));
            Assert.Equal(source.Subject,exchanged.Subject);
            Assert.True(exchanged.TryGetClaim("sid",out var session) && session.Value==source.GetClaim("sid").Value);
            Assert.InRange((exchanged.ValidTo-exchanged.IssuedAt).TotalSeconds,1,60);
            Assert.False(exchanged.TryGetClaim("cnf",out _));
            Assert.Equal("crm-api",exchanged.GetClaim("azp").Value);
            Assert.Equal("Bearer",exchanged.GetClaim("typ").Value);
            var signed=envelope.RootElement.GetProperty("access_token").GetString()!;
            async Task<(HttpStatusCode Status,bool? Active)> Introspect(string candidate)
            {
                using var response=await issuer.PostAsync(oidc+"token/introspect",new FormUrlEncodedContent(new Dictionary<string,string>{
                    ["client_id"]=authority,["client_secret"]=authoritySecret,["token"]=candidate}),ct);
                if (response.StatusCode!=HttpStatusCode.OK) return (response.StatusCode,null);
                using var status=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                return (response.StatusCode,status.RootElement.GetProperty("active").GetBoolean());
            }
            async Task<bool> Active(string candidate) => (await Introspect(candidate)).Active is true;
            async Task Logout()
            {
                using var result=await admin.PostAsync($"admin/realms/{Realm}/users/{source.Subject}/logout",null,ct);
                Assert.True(result.IsSuccessStatusCode);
                var afterLogout=await Introspect(signed);
                Assert.Equal(HttpStatusCode.OK,afterLogout.Status);
                Assert.Equal(false,afterLogout.Active);
            }
            await MembershipAuthorityListenerFixture.CheckAsync(Issuer,
                async ()=>new JsonWebKeySet(await issuer.GetStringAsync(oidc+"certs",ct)).Keys
                    .Where(k=>k.Use=="sig" && k.Kty=="RSA" && k.Alg=="RS256").Cast<SecurityKey>().ToArray(),
                Active,Logout,signed,machineToken,original,source.Subject,publication,ct);
        });
    }

    private sealed record Issuance(bool InstallScope);

    private static async Task<Issuance> IssueAsync(Uri local,string username,string password,bool requestScope,CancellationToken ct,Func<JsonElement,Task>? inspect=null)
    {
        using var client=new HttpClient(new HttpClientHandler {AllowAutoRedirect=false,UseProxy=false,UseCookies=false}) {BaseAddress=local};
        var endpoint="realms/"+Realm+"/protocol/openid-connect/";
        var verifier=Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var nonce=Guid.NewGuid().ToString("N");
        var state=Guid.NewGuid().ToString("N");
        using var query=new FormUrlEncodedContent(new Dictionary<string,string>{{"client_id",Client},{"redirect_uri",Callback},
            {"response_type","code"},{"scope",requestScope ? "openid "+Scope : "openid"},{"state",state},{"nonce",nonce},
            {"code_challenge_method","S256"},{"code_challenge",Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))}});
        using var page=await client.GetAsync(endpoint+"auth?"+await query.ReadAsStringAsync(ct),ct);
        Assert.Equal(HttpStatusCode.OK,page.StatusCode);
        var html=await page.Content.ReadAsStringAsync(ct);
        var match=Regex.Match(html,"<form[^>]*id=\"kc-form-login\"[^>]*action=\"([^\"]+)\"",RegexOptions.CultureInvariant);
        Assert.True(match.Success,"Expected standard Keycloak login form.");
        var submit=new Uri(WebUtility.HtmlDecode(match.Groups[1].Value));
        Assert.True(submit.GetLeftPart(UriPartial.Path)==Issuer+"/login-actions/authenticate");
        using var form=new FormUrlEncodedContent(new Dictionary<string,string>{{"username",username},{"password",password}});
        // The fixture transports the public HTTPS issuer over a loopback HTTP port.
        // Apply browser cookie scope at the public URI while keeping transport local.
        var cookies=new CookieContainer();
        foreach (var cookie in page.Headers.GetValues("Set-Cookie"))
            cookies.SetCookies(new Uri(Issuer+"/protocol/openid-connect/auth"),cookie);
        using var submission=new HttpRequestMessage(HttpMethod.Post,submit.PathAndQuery){Content=form};
        submission.Headers.Add("Cookie",cookies.GetCookieHeader(submit));
        using var login=await client.SendAsync(submission,ct);
        Assert.Equal(HttpStatusCode.Found,login.StatusCode);
        var redirect=login.Headers.Location!;
        Assert.True(redirect.GetLeftPart(UriPartial.Path)==Callback);
        var result=Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(redirect.Query);
        Assert.True(result["state"]==state && result["code"].Count==1);
        using var exchange=new FormUrlEncodedContent(new Dictionary<string,string>{{"grant_type","authorization_code"},
            {"client_id",Client},{"redirect_uri",Callback},{"code_verifier",verifier},{"code",result["code"].ToString()}});
        using var response=await client.PostAsync(endpoint+"token",exchange,ct);
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        using var tokens=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        var keys=new JsonWebKeySet(await client.GetStringAsync(endpoint+"certs",ct));
        async Task<JsonDocument> VerifyAsync(string field,string audience)
        {
            var value=tokens.RootElement.GetProperty(field).GetString()!;
            var validated=await new JsonWebTokenHandler().ValidateTokenAsync(value,new TokenValidationParameters {
                ValidateIssuer=true,ValidIssuer=Issuer,ValidateAudience=true,ValidAudience=audience,
                ValidateIssuerSigningKey=true,IssuerSigningKeys=keys.GetSigningKeys(),ValidAlgorithms=[SecurityAlgorithms.RsaSha256],
                RequireSignedTokens=true,RequireExpirationTime=true,ValidateLifetime=true,ClockSkew=TimeSpan.Zero});
            Assert.True(validated.IsValid,"Provider signature, issuer, audience or time failed.");
            return JsonDocument.Parse(Base64Url.DecodeFromChars(((JsonWebToken)validated.SecurityToken).EncodedPayload),
                new JsonDocumentOptions {AllowDuplicateProperties=false});
        }
        using var access=await VerifyAsync("access_token","crm-api");
        using var identity=await VerifyAsync("id_token",Client);
        var a=access.RootElement;
        var i=identity.RootElement;
        var idAudience=i.GetProperty("aud");
        Assert.True(idAudience.ValueKind==JsonValueKind.Array &&
            idAudience.EnumerateArray().Any(audience=>audience.ValueEquals("crm-api")));
        Assert.True(a.GetProperty("typ").ValueEquals("Bearer"));
        Assert.True(!i.TryGetProperty("typ",out var purpose) || !purpose.ValueEquals("Bearer"));
        Assert.True(i.GetProperty("nonce").ValueEquals(nonce) && i.GetProperty("sub").GetString()==a.GetProperty("sub").GetString());
        Assert.True(a.GetProperty("azp").ValueEquals(Client));
        if (inspect is not null) await inspect(tokens.RootElement);
        return new(a.GetProperty("scope").GetString()!.Split(' ').Contains(Scope,StringComparer.Ordinal));
    }
}
