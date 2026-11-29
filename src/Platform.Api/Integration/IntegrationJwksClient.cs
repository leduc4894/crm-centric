using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Platform.Infrastructure.Integration;

namespace Platform.Api.Integration;

internal sealed class IntegrationJwksEvidence(List<RSA> owned,List<SecurityKey> keys,long started) : IDisposable
{
    private int disposed;
    internal IReadOnlyCollection<SecurityKey> Keys => Volatile.Read(ref disposed)==0 ? keys : throw new ObjectDisposedException(nameof(IntegrationJwksEvidence));
    internal bool IsFresh => Volatile.Read(ref disposed)==0 && Stopwatch.GetElapsedTime(started)<TimeSpan.FromSeconds(5);
    public void Dispose() { if (Interlocked.Exchange(ref disposed,1)==0) foreach (var key in owned) key.Dispose(); }
    public override string ToString() => nameof(IntegrationJwksEvidence);
}

// Live public keys, not an authorization decision. Transport and trust policy
// are operator-managed; fixture root is never supplied by production config.
internal sealed class IntegrationJwksClient : IDisposable
{
    private readonly Uri endpoint;
    private readonly FetchPolicy policy;
    private readonly Func<string,CancellationToken,Task<IPAddress[]>> resolve;
    private readonly X509Certificate2? fixtureRoot;
    internal IntegrationJwksClient(Uri endpoint,IReadOnlyCollection<string> operatorOrigins,IReadOnlyCollection<IPNetwork> privateNetworks,
        Func<string,CancellationToken,Task<IPAddress[]>> resolve,X509Certificate2? fixtureRoot=null)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(endpoint); ArgumentNullException.ThrowIfNull(operatorOrigins); ArgumentNullException.ThrowIfNull(privateNetworks); ArgumentNullException.ThrowIfNull(resolve);
            if ((!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) || endpoint.OriginalString.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || endpoint.OriginalString.Contains('#') || privateNetworks.Count>256)
                throw new ArgumentException();
            if (!InstallationEgressPolicyProfile.Validate(operatorOrigins).Contains(InstallationManifestProjection.Origin(endpoint),StringComparer.Ordinal)) throw new ArgumentException();
            IPNetwork[] allowed=[IPNetwork.Parse("10.0.0.0/8"),IPNetwork.Parse("172.16.0.0/12"),IPNetwork.Parse("192.168.0.0/16"),IPNetwork.Parse("fc00::/7")];
            if (privateNetworks.Any(network => !allowed.Any(range => network.PrefixLength>=range.PrefixLength && range.Contains(network.BaseAddress)))) throw new ArgumentException();
            policy=new FetchPolicy(endpoint,operatorPrivateNetworks:privateNetworks); policy.Validate(endpoint);
            this.endpoint=endpoint; this.resolve=resolve; this.fixtureRoot=fixtureRoot;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or ManifestFetchException) { throw new ArgumentException("INTEGRATION_AUTH_CONFIGURATION_INVALID"); }
    }

    internal async Task<IntegrationJwksEvidence> FetchAsync(Guid correlation,CancellationToken ct)
    {
        if (correlation==Guid.Empty) correlation=Guid.NewGuid();
        var started=Stopwatch.GetTimestamp(); var owned=new List<RSA>(); var keys=new List<SecurityKey>();
        try
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var chain=new X509ChainPolicy { DisableCertificateDownloads=true,RevocationMode=fixtureRoot is null ? X509RevocationMode.Offline : X509RevocationMode.NoCheck,
                VerificationFlags=X509VerificationFlags.NoFlag,ApplicationPolicy={new Oid("1.3.6.1.5.5.7.3.1")} };
            if (fixtureRoot is not null) { chain.TrustMode=X509ChainTrustMode.CustomRootTrust; chain.CustomTrustStore.Add(fixtureRoot); }
            using var handler=new SocketsHttpHandler {
                AllowAutoRedirect=false,UseProxy=false,UseCookies=false,ActivityHeadersPropagator=null,MaxResponseHeadersLength=16,
                PooledConnectionLifetime=TimeSpan.Zero,SslOptions=new SslClientAuthenticationOptions { CertificateChainPolicy=chain,AllowTlsResume=false },
                ConnectCallback=async (context,cancel) => {
                    if (!string.Equals(context.DnsEndPoint.Host,endpoint.IdnHost,StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port!=endpoint.Port) throw new InvalidOperationException();
                    var addresses=IPAddress.TryParse(endpoint.Host,out var literal) ? [literal] : await resolve(endpoint.IdnHost,cancel);
                    if (addresses.Length is <1 or >64 || addresses.Any(address => !policy.Allows(address))) throw new InvalidOperationException();
                    var socket=new Socket(addresses[0].AddressFamily,SocketType.Stream,ProtocolType.Tcp);
                    try { await socket.ConnectAsync(new IPEndPoint(addresses[0],endpoint.Port),cancel); return new NetworkStream(socket,ownsSocket:true); }
                    catch { socket.Dispose(); throw; }
                }
            };
            using var http=new HttpClient(handler) { Timeout=Timeout.InfiniteTimeSpan };
            using var response=await http.GetAsync(endpoint,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if (response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentLength>65536 || !ValidContentType(response.Content.Headers)) throw new InvalidDataException();
            await using var stream=await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer=new MemoryStream(); var chunk=new byte[4096];
            try
            {
                int count; while ((count=await stream.ReadAsync(chunk,deadline.Token))!=0) { if (buffer.Length+count>65536) throw new InvalidDataException(); buffer.Write(chunk,0,count); }
                if (!buffer.TryGetBuffer(out var held)) throw new InvalidDataException();
                using var json=JsonDocument.Parse(held.AsMemory(0,(int)buffer.Length),new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
                var root=json.RootElement;
                if (root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("keys",out var array) || array.ValueKind!=JsonValueKind.Array || array.GetArrayLength() is <1 or >32) throw new InvalidDataException();
                var ids=new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in array.EnumerateArray())
                {
                    if (item.ValueKind!=JsonValueKind.Object || !item.TryGetProperty("kid",out var kid) || kid.ValueKind!=JsonValueKind.String || kid.GetString() is not { Length:>0 and <=256 } id || !ids.Add(id) ||
                        !item.TryGetProperty("kty",out var type) || type.ValueKind!=JsonValueKind.String ||
                        new[] { "d","p","q","dp","dq","qi","oth" }.Any(name => item.TryGetProperty(name,out _))) throw new InvalidDataException();
                    if (!type.ValueEquals("RSA")) continue;
                    if ((item.TryGetProperty("alg",out var alg) && (alg.ValueKind!=JsonValueKind.String || !alg.ValueEquals("RS256"))) ||
                        (item.TryGetProperty("use",out var use) && (use.ValueKind!=JsonValueKind.String || !use.ValueEquals("sig")))) continue;
                    if (item.TryGetProperty("key_ops",out var operations) && (operations.ValueKind!=JsonValueKind.Array || operations.GetArrayLength()!=1 || !operations[0].ValueEquals("verify"))) throw new InvalidDataException();
                    var modulus=Decode(item,"n",256,1024); var exponent=Decode(item,"e",1,8);
                    try
                    {
                        var rsa=RSA.Create();
                        try { rsa.ImportParameters(new RSAParameters { Modulus=modulus,Exponent=exponent }); if (rsa.KeySize<2048) throw new InvalidDataException(); }
                        catch { rsa.Dispose(); throw; }
                        owned.Add(rsa); keys.Add(new RsaSecurityKey(rsa) { KeyId=id });
                    }
                    finally { CryptographicOperations.ZeroMemory(modulus); CryptographicOperations.ZeroMemory(exponent); }
                }
                if (keys.Count==0 || Stopwatch.GetElapsedTime(started)>=TimeSpan.FromSeconds(5)) throw new InvalidDataException();
                var result=new IntegrationJwksEvidence(owned,keys,started); owned=[]; return result;
            }
            finally { CryptographicOperations.ZeroMemory(chunk); if (buffer.TryGetBuffer(out var held)) CryptographicOperations.ZeroMemory(held.AsSpan()); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or InvalidOperationException or SocketException or ArgumentException or JsonException or CryptographicException or FormatException)
        { throw new IntegrationIntrospectionException("INTEGRATION_AUTH_UNAVAILABLE",correlation); }
        finally { foreach (var key in owned) key.Dispose(); }
    }

    private static byte[] Decode(JsonElement item,string name,int minimum,int maximum)
    {
        if (!item.TryGetProperty(name,out var value) || value.ValueKind!=JsonValueKind.String || value.GetString() is not { Length:>0 and <=2048 } text) throw new InvalidDataException();
        var bytes=Base64UrlEncoder.DecodeBytes(text);
        if (bytes.Length<minimum || bytes.Length>maximum || Base64UrlEncoder.Encode(bytes)!=text) { CryptographicOperations.ZeroMemory(bytes); throw new InvalidDataException(); }
        return bytes;
    }
    private static bool ValidContentType(HttpContentHeaders headers)
    {
        if (!headers.NonValidated.TryGetValues("Content-Type",out var raw) || raw.Count!=1 || !MediaTypeHeaderValue.TryParse(raw.First(),out var media)) return false;
        return string.Equals(media.MediaType,"application/json",StringComparison.OrdinalIgnoreCase) && media.Parameters.All(p => string.Equals(p.Name,"charset",StringComparison.OrdinalIgnoreCase)) &&
            media.Parameters.Count<=1 && (media.CharSet is null || string.Equals(media.CharSet.Trim('"'),"utf-8",StringComparison.OrdinalIgnoreCase));
    }
    public void Dispose() { }
}
