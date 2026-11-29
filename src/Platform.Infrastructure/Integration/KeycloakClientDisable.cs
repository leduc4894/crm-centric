using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Platform.Infrastructure.Integration;

internal sealed class KeycloakClientDisableException(string reason, Guid correlation) : Exception(reason)
{
    internal string Reason { get; } = reason;
    internal Guid CorrelationId { get; } = correlation;
}

// Issuer-side client disable only. This neither revokes already delivered
// material at the receiver nor proves that CRM's authorization gate is enforced.
// The caller must commit a deny fence before the network call and recheck the
// operator profile after it; this adapter is not registered as a runtime path.
internal sealed class KeycloakClientDisable : IDisposable
{
    private readonly HttpClient client;
    private KeycloakClientDisable(HttpClient client) => this.client=client;
    internal bool MatchesOrigin(string expected) => client.BaseAddress is not null &&
        string.Equals(client.BaseAddress.GetLeftPart(UriPartial.Authority),expected,StringComparison.Ordinal);

    internal static KeycloakClientDisable Create(Uri origin,IReadOnlyCollection<string> allowedOrigins,
        IReadOnlyCollection<IPNetwork> privateNetworks,Func<string,CancellationToken,Task<IPAddress[]>> resolve) =>
        Create(origin,allowedOrigins,privateNetworks,resolve,null);

    // Custom root is exclusively for isolated HTTPS fixtures.
    internal static KeycloakClientDisable Create(Uri origin,IReadOnlyCollection<string> allowedOrigins,
        IReadOnlyCollection<IPNetwork> privateNetworks,Func<string,CancellationToken,Task<IPAddress[]>> resolve,X509Certificate2? fixtureRoot)
    {
        ArgumentNullException.ThrowIfNull(origin); ArgumentNullException.ThrowIfNull(allowedOrigins);
        ArgumentNullException.ThrowIfNull(privateNetworks); ArgumentNullException.ThrowIfNull(resolve);
        if ((!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) || !origin.IsAbsoluteUri || origin.Scheme!=Uri.UriSchemeHttps || origin.UserInfo.Length!=0 || origin.AbsolutePath!="/" || origin.Query.Length!=0 || origin.Fragment.Length!=0 ||
            !InstallationEgressPolicyProfile.Validate(allowedOrigins).Contains(InstallationManifestProjection.Origin(origin),StringComparer.Ordinal))
            throw new ArgumentException("INSTALL_ISSUER_CONFIGURATION_INVALID");
        IPNetwork[] permitted=[IPNetwork.Parse("10.0.0.0/8"),IPNetwork.Parse("172.16.0.0/12"),IPNetwork.Parse("192.168.0.0/16"),IPNetwork.Parse("fc00::/7")];
        if (privateNetworks.Count>256 || privateNetworks.Any(network => !permitted.Any(range => network.PrefixLength>=range.PrefixLength && range.Contains(network.BaseAddress))))
            throw new ArgumentException("INSTALL_ISSUER_CONFIGURATION_INVALID");
        var policy=new FetchPolicy(origin,operatorPrivateNetworks:privateNetworks); policy.Validate(origin);
        var chainPolicy=new X509ChainPolicy {
            // Do not let certificate-provided CRL URLs bypass the pinned egress
            // policy. Production requires locally cached, current revocation data.
            DisableCertificateDownloads=true,RevocationMode=fixtureRoot is null ? X509RevocationMode.Offline : X509RevocationMode.NoCheck,
            VerificationFlags=X509VerificationFlags.NoFlag,ApplicationPolicy={new Oid("1.3.6.1.5.5.7.3.1")}
        };
        if (fixtureRoot is not null) { chainPolicy.TrustMode=X509ChainTrustMode.CustomRootTrust; chainPolicy.CustomTrustStore.Add(fixtureRoot); }
        var handler=new SocketsHttpHandler {
            AllowAutoRedirect=false,UseProxy=false,UseCookies=false,ActivityHeadersPropagator=null,MaxResponseHeadersLength=16,
            PooledConnectionLifetime=TimeSpan.Zero,
            SslOptions=new SslClientAuthenticationOptions { CertificateChainPolicy=chainPolicy,AllowTlsResume=false },
            ConnectCallback=async (context,ct) => {
                if (!string.Equals(context.DnsEndPoint.Host,origin.IdnHost,StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port!=origin.Port)
                    throw new InvalidOperationException("INSTALL_ISSUER_UNAVAILABLE");
                var addresses=IPAddress.TryParse(origin.Host,out var literal) ? [literal] : await resolve(origin.IdnHost,ct);
                if (addresses.Length==0 || addresses.Any(address => !policy.Allows(address))) throw new InvalidOperationException("INSTALL_ISSUER_UNAVAILABLE");
                var socket=new Socket(addresses[0].AddressFamily,SocketType.Stream,ProtocolType.Tcp);
                try { await socket.ConnectAsync(new IPEndPoint(addresses[0],origin.Port),ct); return new NetworkStream(socket,ownsSocket:true); }
                catch { socket.Dispose(); throw; }
            }
        };
        return new(new HttpClient(handler) { BaseAddress=origin,Timeout=Timeout.InfiniteTimeSpan });
    }

    internal Task<bool> DisableAsync(string adminToken,string realm,Guid id,string expectedClientId,Guid correlation,CancellationToken ct) =>
        DisableCoreAsync(client,adminToken,realm,id,expectedClientId,correlation,ct);

    // Test-only seam for an isolated Keycloak with numeric loopback HTTP.
    internal static KeycloakClientDisable CreateLoopbackFixture(Uri origin)
    {
        if (!origin.IsAbsoluteUri || origin.Scheme!=Uri.UriSchemeHttp ||
            !(string.Equals(origin.Host,"localhost",StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(origin.Host,out var address) && IPAddress.IsLoopback(address)) ||
            origin.UserInfo.Length!=0 || origin.AbsolutePath!="/" || origin.Query.Length!=0 || origin.Fragment.Length!=0) throw new ArgumentException();
        return new(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect=false,UseProxy=false,UseCookies=false,ActivityHeadersPropagator=null,MaxResponseHeadersLength=16,PooledConnectionLifetime=TimeSpan.Zero,
            ConnectCallback=async (context,ct) => {
                if (!string.Equals(context.DnsEndPoint.Host,origin.Host,StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port!=origin.Port) throw new InvalidOperationException();
                var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
                try { await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback,origin.Port),ct); return new NetworkStream(socket,ownsSocket:true); }
                catch { socket.Dispose(); throw; }
            } }) {
            BaseAddress=origin,Timeout=Timeout.InfiniteTimeSpan
        });
    }

    private static async Task<bool> DisableCoreAsync(HttpClient http,string token,string realm,Guid id,string expectedClientId,Guid correlation,CancellationToken ct)
    {
        if (correlation==Guid.Empty) correlation=Guid.NewGuid();
        if (id==Guid.Empty || realm is "." or ".." || !Regex.IsMatch(realm ?? "","\\A[a-zA-Z0-9._-]{1,128}\\z",RegexOptions.CultureInvariant) ||
            string.IsNullOrWhiteSpace(expectedClientId) || expectedClientId.Length>512 || expectedClientId.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(token) || token.Length>16384 || token.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new KeycloakClientDisableException("INSTALL_ISSUER_UNAVAILABLE",correlation);
        var path=$"admin/realms/{realm}/clients/{id:D}";
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var current=await ReadAsync(http,path,token,id,expectedClientId,deadline.Token);
            if (current is null) return false;
            if (current.Value)
            {
                using var request=new HttpRequestMessage(HttpMethod.Put,path);
                request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
                request.Content=new ByteArrayContent("{\"enabled\":false}"u8.ToArray());
                request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
                using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
                if (response.StatusCode!=HttpStatusCode.NoContent) throw new InvalidDataException();
            }
            return await ReadAsync(http,path,token,id,expectedClientId,deadline.Token)==false;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException or InvalidOperationException)
        { throw new KeycloakClientDisableException("INSTALL_ISSUER_UNAVAILABLE",correlation); }
    }

    private static async Task<bool?> ReadAsync(HttpClient http,string path,string token,Guid id,string expected,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,path);
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
        if (response.StatusCode==HttpStatusCode.NotFound) return null;
        if (response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentLength>65536 ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType,"application/json",StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        await using var stream=await response.Content.ReadAsStreamAsync(ct);
        using var buffer=new MemoryStream(); var chunk=new byte[4096];
        try
        {
            int count;
            while ((count=await stream.ReadAsync(chunk,ct))!=0) { if (buffer.Length+count>65536) throw new InvalidDataException(); buffer.Write(chunk,0,count); }
            if (!buffer.TryGetBuffer(out var data)) throw new InvalidDataException();
            using var json=JsonDocument.Parse(data.AsMemory(0,(int)buffer.Length),new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=20 });
            var root=json.RootElement;
            if (root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("id",out var actualId) || actualId.ValueKind!=JsonValueKind.String || actualId.GetString()!=id.ToString("D") ||
                !root.TryGetProperty("clientId",out var clientId) || clientId.ValueKind!=JsonValueKind.String || clientId.GetString()!=expected ||
                !root.TryGetProperty("enabled",out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            return enabled.GetBoolean();
        }
        finally { CryptographicOperations.ZeroMemory(chunk); if (buffer.TryGetBuffer(out var held)) CryptographicOperations.ZeroMemory(held.AsSpan()); }
    }
    public void Dispose() => client.Dispose();
}
