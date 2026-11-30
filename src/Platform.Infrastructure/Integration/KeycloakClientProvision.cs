using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Platform.Infrastructure.Integration;

internal sealed record DisabledIssuerClient(Guid ClientUuid,string ClientId);
internal sealed class KeycloakClientProvisionException(string reason,Guid correlation) : Exception(reason)
{
    internal string Reason { get; }=reason;
    internal Guid CorrelationId { get; }=correlation;
}

// Unregistered adapter. The caller must first commit a durable provisioning
// intent and store the exact secret in Vault; a disabled client is not an
// activation or proof that the issuer profile is safe in deployment.
internal sealed class KeycloakClientProvision : IDisposable
{
    private readonly HttpClient client;
    private readonly bool loopbackFixture;
    private readonly Func<CancellationToken,Task>? afterFixtureCreate;
    private readonly Func<CancellationToken,Task>? beforeFixtureCreate;
    private readonly KeycloakModuleIdentityScope? identityScope;
    private KeycloakClientProvision(HttpClient client,bool loopbackFixture=false,KeycloakModuleIdentityScope? identityScope=null,Func<CancellationToken,Task>? afterFixtureCreate=null,Func<CancellationToken,Task>? beforeFixtureCreate=null)
    { this.client=client; this.loopbackFixture=loopbackFixture; this.identityScope=identityScope; this.afterFixtureCreate=afterFixtureCreate; this.beforeFixtureCreate=beforeFixtureCreate; }
    internal bool MatchesOrigin(string expected) => loopbackFixture || client.BaseAddress is not null &&
        string.Equals(client.BaseAddress.GetLeftPart(UriPartial.Authority),expected,StringComparison.Ordinal);
    internal bool MatchesModuleRealm(string origin,string realm) =>
        identityScope is not null && identityScope.Realm == realm && MatchesOrigin(origin);
    internal static string ClientIdFor(Guid installation,Guid generation,string audience) =>
        $"crm-install-{installation:N}-{generation:N}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(audience)))}";

    internal static KeycloakClientProvision Create(Uri origin,IReadOnlyCollection<string> allowedOrigins,IReadOnlyCollection<IPNetwork> privateNetworks,
        Func<string,CancellationToken,Task<IPAddress[]>> resolve,X509Certificate2? fixtureRoot=null,KeycloakModuleIdentityScope? identityScope=null)
    {
        if ((!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) || origin is null || allowedOrigins is null || privateNetworks is null || resolve is null ||
            !origin.IsAbsoluteUri || origin.Scheme!=Uri.UriSchemeHttps || origin.UserInfo.Length!=0 || origin.AbsolutePath!="/" || origin.Query.Length!=0 || origin.Fragment.Length!=0 ||
            !InstallationEgressPolicyProfile.Validate(allowedOrigins).Contains(InstallationManifestProjection.Origin(origin),StringComparer.Ordinal))
            throw new ArgumentException("INSTALL_ISSUER_CONFIGURATION_INVALID");
        IPNetwork[] allowed=[IPNetwork.Parse("10.0.0.0/8"),IPNetwork.Parse("172.16.0.0/12"),IPNetwork.Parse("192.168.0.0/16"),IPNetwork.Parse("fc00::/7")];
        if (privateNetworks.Count>256 || privateNetworks.Any(network => !allowed.Any(range => network.PrefixLength>=range.PrefixLength && range.Contains(network.BaseAddress))))
            throw new ArgumentException("INSTALL_ISSUER_CONFIGURATION_INVALID");
        var policy=new FetchPolicy(origin,operatorPrivateNetworks:privateNetworks); policy.Validate(origin);
        var chain=new X509ChainPolicy { DisableCertificateDownloads=true,RevocationMode=fixtureRoot is null ? X509RevocationMode.Offline : X509RevocationMode.NoCheck,
            VerificationFlags=X509VerificationFlags.NoFlag,ApplicationPolicy={new Oid("1.3.6.1.5.5.7.3.1")} };
        if (fixtureRoot is not null) { chain.TrustMode=X509ChainTrustMode.CustomRootTrust; chain.CustomTrustStore.Add(fixtureRoot); }
        var handler=new SocketsHttpHandler { AllowAutoRedirect=false,UseProxy=false,UseCookies=false,ActivityHeadersPropagator=null,MaxResponseHeadersLength=16,
            PooledConnectionLifetime=TimeSpan.Zero,SslOptions=new SslClientAuthenticationOptions { CertificateChainPolicy=chain,AllowTlsResume=false },
            ConnectCallback=async (context,ct) => {
                if (!string.Equals(context.DnsEndPoint.Host,origin.IdnHost,StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port!=origin.Port) throw new InvalidOperationException();
                var addresses=IPAddress.TryParse(origin.Host,out var literal) ? [literal] : await resolve(origin.IdnHost,ct);
                if (addresses.Length==0 || addresses.Any(address => !policy.Allows(address))) throw new InvalidOperationException();
                var socket=new Socket(addresses[0].AddressFamily,SocketType.Stream,ProtocolType.Tcp);
                try { await socket.ConnectAsync(new IPEndPoint(addresses[0],origin.Port),ct); return new NetworkStream(socket,ownsSocket:true); }
                catch { socket.Dispose(); throw; }
            } };
        return new(new HttpClient(handler) { BaseAddress=origin,Timeout=Timeout.InfiniteTimeSpan },identityScope:identityScope);
    }

    // Test-only seam for an isolated Keycloak on numeric loopback.
    internal static KeycloakClientProvision CreateLoopbackFixture(Uri origin,KeycloakModuleIdentityScope? identityScope=null,Func<CancellationToken,Task>? afterFixtureCreate=null,Func<CancellationToken,Task>? beforeFixtureCreate=null)
    {
        if (!origin.IsAbsoluteUri || origin.Scheme!=Uri.UriSchemeHttp || !IPAddress.TryParse(origin.Host,out var ip) || !IPAddress.IsLoopback(ip) ||
            origin.UserInfo.Length!=0 || origin.AbsolutePath!="/" || origin.Query.Length!=0 || origin.Fragment.Length!=0) throw new ArgumentException();
        return new(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect=false,UseProxy=false,UseCookies=false,ActivityHeadersPropagator=null,MaxResponseHeadersLength=16,PooledConnectionLifetime=TimeSpan.Zero }) {
            BaseAddress=origin,Timeout=Timeout.InfiniteTimeSpan },loopbackFixture:true,identityScope:identityScope,afterFixtureCreate:afterFixtureCreate,beforeFixtureCreate:beforeFixtureCreate);
    }

    // Unregistered primitive: the caller must first authorize the exact client,
    // persist an intent and reconcile uncertain responses. An error is not
    // evidence that no permission exists, and never permits activation.
    internal async Task<bool> GrantClientPermissionAsync(string adminToken,string realm,Guid permissionsClient,Guid account,Guid target,Guid correlation,CancellationToken ct)
    {
        if (correlation == Guid.Empty) correlation = Guid.NewGuid();
        // A direct Keycloak grant bypasses the CRM lease on every subsequent use.
        // Until independent enforcement is available, exercise it only in the isolated fixture.
        if (!loopbackFixture)
            throw new KeycloakClientProvisionException("INSTALL_ISSUER_PERMISSION_DELEGATION_DISABLED", correlation);
        if (permissionsClient==Guid.Empty || account==Guid.Empty || target==Guid.Empty || target==permissionsClient ||
            realm is "." or ".." || !Regex.IsMatch(realm ?? "","\\A[a-zA-Z0-9._-]{1,128}\\z",RegexOptions.CultureInvariant) ||
            string.IsNullOrWhiteSpace(adminToken) || adminToken.Length>16384 || adminToken.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new KeycloakClientProvisionException("INSTALL_ISSUER_CONFIGURATION_INVALID",correlation);
        var basePath=$"admin/realms/{realm}/clients/{permissionsClient:D}/authz/resource-server";
        var policyName=$"crm-issuer-{account:N}-{target:N}";
        var permissionName=$"crm-issuer-grant-{account:N}-{target:N}";
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var writeAttempted = false;
        async Task<bool> Create(string path,object body)
        {
            using var lookup = new HttpRequestMessage(HttpMethod.Get, $"admin/realms/{realm}/clients/{permissionsClient:D}");
            lookup.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
            using var identity = await client.SendAsync(lookup, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (identity.StatusCode != HttpStatusCode.OK)
                throw new KeycloakClientProvisionException(writeAttempted ? "INSTALL_ISSUER_PERMISSION_UNKNOWN" : "INSTALL_ISSUER_PERMISSION_SERVER_UNAVAILABLE", correlation);
            await identity.Content.LoadIntoBufferAsync(65536, deadline.Token);
            var representation = await identity.Content.ReadAsByteArrayAsync(deadline.Token);
            try
            {
                using var document = JsonDocument.Parse(representation, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 20 });
                var server = document.RootElement;
                if (!server.TryGetProperty("id"u8, out var id) || !id.TryGetGuid(out var actual) || actual != permissionsClient ||
                    !server.TryGetProperty("clientId"u8, out var name) || name.GetString() != "admin-permissions")
                    throw new KeycloakClientProvisionException(writeAttempted ? "INSTALL_ISSUER_PERMISSION_UNKNOWN" : "INSTALL_ISSUER_PERMISSION_SERVER_INVALID", correlation);
            }
            finally { CryptographicOperations.ZeroMemory(representation); }
            var bytes=JsonSerializer.SerializeToUtf8Bytes(body);
            try
            {
                using var request=new HttpRequestMessage(HttpMethod.Post,basePath+path);
                request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",adminToken);
                request.Content=new ByteArrayContent(bytes);
                request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
                writeAttempted = true;
                using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
                return response.StatusCode==HttpStatusCode.Created;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        try
        {
            if (!await Create("/policy/user",new { name=policyName,logic="POSITIVE",users=new[] { account.ToString("D") } }))
                throw new KeycloakClientProvisionException("INSTALL_ISSUER_PERMISSION_UNKNOWN",correlation);
            if (!await Create("/permission/scope",new { name=permissionName,resourceType="Clients",scopes=new[] { "view","manage" },resources=new[] { target.ToString("D") },policies=new[] { policyName } }))
                throw new KeycloakClientProvisionException("INSTALL_ISSUER_PERMISSION_UNKNOWN",correlation);
            return true;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException or JsonException)
        { throw new KeycloakClientProvisionException(writeAttempted ? "INSTALL_ISSUER_PERMISSION_UNKNOWN" : "INSTALL_ISSUER_PERMISSION_SERVER_UNAVAILABLE",correlation); }
    }

    internal async Task<DisabledIssuerClient?> CreateDisabledAsync(string adminToken,string realm,Guid installation,Guid generation,Guid operation,
        string audience,string gateAudience,IReadOnlyCollection<string> scopes,ReadOnlyMemory<byte> secret,Guid correlation,CancellationToken ct)
    {
        if (correlation==Guid.Empty) correlation=Guid.NewGuid();
        if (!ValidPreparationRealm(realm,scopes) || installation==Guid.Empty || generation==Guid.Empty || operation==Guid.Empty || secret.Length!=32 ||
            realm is "." or ".." || !Regex.IsMatch(realm ?? "","\\A[a-zA-Z0-9._-]{1,128}\\z",RegexOptions.CultureInvariant) ||
            string.IsNullOrWhiteSpace(adminToken) || adminToken.Length>16384 || adminToken.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) ||
            string.IsNullOrWhiteSpace(audience) || audience.Length>2048 || audience.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(gateAudience) || gateAudience.Length>512 || gateAudience.Any(char.IsControl) ||
            scopes is null || scopes.Count>128 || scopes.Distinct(StringComparer.Ordinal).Count()!=scopes.Count || scopes.Any(s => string.IsNullOrWhiteSpace(s) || s.Length>256 || s.Any(c => c<=' ' || c>'~')))
            throw new KeycloakClientProvisionException("INSTALL_ISSUER_CONFIGURATION_INVALID",correlation);
        var clientId=ClientIdFor(installation,generation,audience);
        var encoded=Base64Url.EncodeToString(secret.Span);
        var mappers = new List<object> {
                new { name="crm-receiver-audience",protocol="openid-connect",protocolMapper="oidc-audience-mapper",consentRequired=false,config=new Dictionary<string,string> { ["included.custom.audience"]=audience,["access.token.claim"]="true",["id.token.claim"]="false" } },
                new { name="crm-gate-audience",protocol="openid-connect",protocolMapper="oidc-audience-mapper",consentRequired=false,config=new Dictionary<string,string> { ["included.custom.audience"]=gateAudience,["access.token.claim"]="true",["id.token.claim"]="false" } }
        };
        if (identityScope is null)
            mappers.Add(new { name="crm-client-identity",protocol="openid-connect",protocolMapper="oidc-hardcoded-claim-mapper",consentRequired=false,config=new Dictionary<string,string> { ["claim.name"]="client_id",["claim.value"]=clientId,["jsonType.label"]="String",["access.token.claim"]="true",["id.token.claim"]="false",["userinfo.token.claim"]="false",["introspection.token.claim"]="true" } });
        var body=JsonSerializer.SerializeToUtf8Bytes(new {
            id=operation.ToString("D"),clientId,secret=encoded,enabled=false,protocol="openid-connect",publicClient=false,serviceAccountsEnabled=true,
            standardFlowEnabled=false,directAccessGrantsEnabled=false,implicitFlowEnabled=false,fullScopeAllowed=false,
            defaultClientScopes=ExpectedDefaults(scopes),optionalClientScopes=Array.Empty<string>(),attributes=new Dictionary<string,string> { ["access.token.lifespan"]="300" },
            protocolMappers=mappers
        });
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            if (!await MatchesIdentityScopeAsync(adminToken, deadline.Token))
                throw new KeycloakClientProvisionException("INSTALL_ISSUER_IDENTITY_SCOPE_INVALID",correlation);
            using var request=new HttpRequestMessage(HttpMethod.Post,$"admin/realms/{realm}/clients");
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",adminToken);
            request.Content=new ByteArrayContent(body); request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
            if (beforeFixtureCreate is not null) await beforeFixtureCreate(deadline.Token);
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if (response.StatusCode==HttpStatusCode.Conflict) return null;
            if (response.StatusCode!=HttpStatusCode.Created) throw new InvalidDataException();
            if (afterFixtureCreate is not null) await afterFixtureCreate(deadline.Token);
            using var read=new HttpRequestMessage(HttpMethod.Get,$"admin/realms/{realm}/clients/{operation:D}");
            read.Headers.Authorization=new AuthenticationHeaderValue("Bearer",adminToken);
            using var current=await client.SendAsync(read,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if (current.StatusCode!=HttpStatusCode.OK || current.Content.Headers.ContentLength>65536) throw new InvalidDataException();
            await using var stream=await current.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer=new MemoryStream(); var chunk=new byte[4096];
            try
            {
                int count;
                while ((count=await stream.ReadAsync(chunk,deadline.Token))!=0)
                { if (buffer.Length+count>65536) throw new InvalidDataException(); buffer.Write(chunk,0,count); }
            }
            catch { if (buffer.TryGetBuffer(out var partial)) CryptographicOperations.ZeroMemory(partial.AsSpan()); throw; }
            finally { CryptographicOperations.ZeroMemory(chunk); }
            var bytes=buffer.ToArray();
            try
            {
                if (bytes.Length>65536) throw new InvalidDataException();
                using var json=JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=20 });
                var root=json.RootElement;
                if (root.GetProperty("id").GetString()!=operation.ToString("D") || root.GetProperty("clientId").GetString()!=clientId ||
                    root.GetProperty("enabled").ValueKind!=JsonValueKind.False || root.GetProperty("publicClient").ValueKind!=JsonValueKind.False ||
                    root.GetProperty("serviceAccountsEnabled").ValueKind!=JsonValueKind.True || root.GetProperty("fullScopeAllowed").ValueKind!=JsonValueKind.False ||
                    root.GetProperty("standardFlowEnabled").ValueKind!=JsonValueKind.False || root.GetProperty("directAccessGrantsEnabled").ValueKind!=JsonValueKind.False)
                    throw new InvalidDataException();
                if (!await RemoveExtraScopesAsync(adminToken,realm,operation,ExpectedDefaults(scopes),deadline.Token)) throw new InvalidDataException();
                return new(operation,clientId);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); if (buffer.TryGetBuffer(out var held)) CryptographicOperations.ZeroMemory(held.AsSpan()); }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException or InvalidOperationException or KeyNotFoundException)
        { throw new KeycloakClientProvisionException("INSTALL_ISSUER_PROVISION_UNKNOWN",correlation); }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    // Reconciliation may remove extra default scopes from a verified disabled
    // client, but never creates or enables one. Non-exact profiles fail closed.
    internal async Task<bool> ReconcileDisabledAsync(string adminToken,string realm,Guid installation,Guid generation,Guid operation,string audience,
        string gateAudience,IReadOnlyCollection<string> scopes,ReadOnlyMemory<byte> secret,Guid correlation,CancellationToken ct)
    {
        if (!ValidPreparationRealm(realm,scopes) || operation==Guid.Empty || installation==Guid.Empty || generation==Guid.Empty || secret.Length!=32 || correlation==Guid.Empty ||
            realm is "." or ".." || !Regex.IsMatch(realm ?? "","\\A[a-zA-Z0-9._-]{1,128}\\z",RegexOptions.CultureInvariant) ||
            string.IsNullOrWhiteSpace(adminToken) || adminToken.Length>16384 || adminToken.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) ||
            string.IsNullOrWhiteSpace(audience) || string.IsNullOrWhiteSpace(gateAudience) || scopes is null || scopes.Count>128)
            return false;
        var clientId=ClientIdFor(installation,generation,audience); var path=$"admin/realms/{realm}/clients/{operation:D}";
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            Task<bool> Check(string suffix,Func<JsonElement,bool> validate) =>
                CheckJsonAsync(adminToken,path+suffix,validate,deadline.Token);
            if (!await MatchesIdentityScopeAsync(adminToken,deadline.Token)) return false;
            if (!await Check("",root => root.GetProperty("id").GetString()==operation.ToString("D") && root.GetProperty("clientId").GetString()==clientId &&
                root.GetProperty("enabled").ValueKind==JsonValueKind.False && root.GetProperty("publicClient").ValueKind==JsonValueKind.False &&
                root.GetProperty("serviceAccountsEnabled").ValueKind==JsonValueKind.True && root.GetProperty("fullScopeAllowed").ValueKind==JsonValueKind.False &&
                root.GetProperty("standardFlowEnabled").ValueKind==JsonValueKind.False && root.GetProperty("directAccessGrantsEnabled").ValueKind==JsonValueKind.False &&
                root.GetProperty("implicitFlowEnabled").ValueKind==JsonValueKind.False && root.GetProperty("protocol").GetString()=="openid-connect" &&
                root.GetProperty("clientAuthenticatorType").GetString()=="client-secret" && root.GetProperty("attributes").GetProperty("access.token.lifespan").GetString()=="300")) return false;
            if (!await Check("/client-secret",root => {
                var actual=Encoding.UTF8.GetBytes(root.GetProperty("value").GetString() ?? ""); var expected=Encoding.UTF8.GetBytes(Base64Url.EncodeToString(secret.Span));
                try { return CryptographicOperations.FixedTimeEquals(actual,expected); }
                finally { CryptographicOperations.ZeroMemory(actual); CryptographicOperations.ZeroMemory(expected); }
            })) return false;
            if (!await RemoveExtraScopesAsync(adminToken,realm,operation,ExpectedDefaults(scopes),deadline.Token)) return false;
            if (!await Check("/default-client-scopes",root => root.ValueKind==JsonValueKind.Array &&
                root.EnumerateArray().All(item => identityScope is null || item.GetProperty("name").GetString() != KeycloakModuleIdentityScope.ScopeName ||
                    (item.TryGetProperty("id",out var id) && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var uuid) && uuid == identityScope.ScopeId)) &&
                root.EnumerateArray().Select(item => item.GetProperty("name").GetString()).Order(StringComparer.Ordinal).SequenceEqual(ExpectedDefaults(scopes).Order(StringComparer.Ordinal),StringComparer.Ordinal))) return false;
            if (!await Check("/optional-client-scopes",root => root.ValueKind==JsonValueKind.Array && root.GetArrayLength()==0)) return false;
            return await Check("/protocol-mappers/models",root => {
                if (root.ValueKind!=JsonValueKind.Array || root.GetArrayLength()!=(identityScope is null ? 3 : 2)) return false;
                var mappers=root.EnumerateArray().ToDictionary(item => item.GetProperty("name").GetString() ?? "",StringComparer.Ordinal);
                bool Mapper(string name,string type,string field,string value)
                {
                    if (!mappers.TryGetValue(name,out var mapper) || mapper.GetProperty("protocol").GetString()!="openid-connect" ||
                        mapper.GetProperty("protocolMapper").GetString()!=type) return false;
                    var config=mapper.GetProperty("config");
                    return (identityScope is null || (config.GetPropertyCount()==5 &&
                        config.GetProperty("introspection.token.claim").GetString()=="true" &&
                        config.GetProperty("userinfo.token.claim").GetString()=="false")) &&
                        config.GetProperty(field).GetString()==value && config.GetProperty("access.token.claim").GetString()=="true" &&
                        config.GetProperty("id.token.claim").GetString()=="false";
                }
                return (identityScope is not null || Mapper("crm-client-identity","oidc-hardcoded-claim-mapper","claim.value",clientId) &&
                    mappers["crm-client-identity"].GetProperty("config").GetProperty("claim.name").GetString()=="client_id" &&
                    mappers["crm-client-identity"].GetProperty("config").GetProperty("introspection.token.claim").GetString()=="true") &&
                    Mapper("crm-receiver-audience","oidc-audience-mapper","included.custom.audience",audience) &&
                    Mapper("crm-gate-audience","oidc-audience-mapper","included.custom.audience",gateAudience);
            });
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        { return false; }
    }

    private bool ValidPreparationRealm(string realm,IReadOnlyCollection<string>? scopes) =>
        identityScope is null ? loopbackFixture : realm == identityScope.Realm && scopes is not null &&
            !scopes.Contains(KeycloakModuleIdentityScope.ScopeName,StringComparer.Ordinal);

    private IReadOnlyCollection<string> ExpectedDefaults(IReadOnlyCollection<string> granted) =>
        identityScope is null ? granted : [.. granted,KeycloakModuleIdentityScope.ScopeName];

    private Task<bool> MatchesIdentityScopeAsync(string token,CancellationToken ct) =>
        identityScope is null ? Task.FromResult(loopbackFixture) :
            CheckJsonAsync(token,$"admin/realms/{identityScope.Realm}/client-scopes/{identityScope.ScopeId:D}",identityScope.Matches,ct);

    private async Task<bool> CheckJsonAsync(string adminToken,string path,Func<JsonElement,bool> validate,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,path);
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",adminToken);
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
        if (response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentLength>65536 ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType,"application/json",StringComparison.OrdinalIgnoreCase)) return false;
        await using var stream=await response.Content.ReadAsStreamAsync(ct);
        using var buffer=new MemoryStream(); var chunk=new byte[4096];
        try
        {
            int count;
            while ((count=await stream.ReadAsync(chunk,ct))!=0) { if (buffer.Length+count>65536) return false; buffer.Write(chunk,0,count); }
            if (!buffer.TryGetBuffer(out var bytes)) return false;
            using var document=JsonDocument.Parse(bytes.AsMemory(0,(int)buffer.Length),new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=20 });
            return validate(document.RootElement);
        }
        finally { CryptographicOperations.ZeroMemory(chunk); if (buffer.TryGetBuffer(out var held)) CryptographicOperations.ZeroMemory(held.AsSpan()); }
    }

    private async Task<bool> RemoveExtraScopesAsync(string token,string realm,Guid operation,IReadOnlyCollection<string> expected,CancellationToken ct)
    {
        var path=$"admin/realms/{realm}/clients/{operation:D}/default-client-scopes";
        using var request=new HttpRequestMessage(HttpMethod.Get,path); request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
        if (response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentLength>65536 ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType,"application/json",StringComparison.OrdinalIgnoreCase)) return false;
        await using var stream=await response.Content.ReadAsStreamAsync(ct);
        using var buffer=new MemoryStream(); var chunk=new byte[4096];
        try
        {
            int count;
            while ((count=await stream.ReadAsync(chunk,ct))!=0) { if (buffer.Length+count>65536) return false; buffer.Write(chunk,0,count); }
            if (!buffer.TryGetBuffer(out var bytes)) return false;
            using var json=JsonDocument.Parse(bytes.AsMemory(0,(int)buffer.Length),new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=20 });
            if (json.RootElement.ValueKind!=JsonValueKind.Array || json.RootElement.GetArrayLength()>256) return false;
            var desired=expected.ToHashSet(StringComparer.Ordinal); var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in json.RootElement.EnumerateArray())
            {
                var name=item.GetProperty("name").GetString(); var id=item.GetProperty("id").GetString();
                if (name is null || !seen.Add(name) || !Guid.TryParseExact(id,"D",out var scopeId) || id!=scopeId.ToString("D")) return false;
                if (desired.Contains(name)) continue;
                using var remove=new HttpRequestMessage(HttpMethod.Delete,path+"/"+id); remove.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
                using var deleted=await client.SendAsync(remove,HttpCompletionOption.ResponseHeadersRead,ct);
                if (deleted.StatusCode!=HttpStatusCode.NoContent) return false;
            }
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(chunk); if (buffer.TryGetBuffer(out var held)) CryptographicOperations.ZeroMemory(held.AsSpan()); }
    }
    public void Dispose() => client.Dispose();
}
