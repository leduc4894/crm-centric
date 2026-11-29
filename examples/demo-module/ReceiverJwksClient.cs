using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

internal sealed class ReceiverJwksEvidence(List<RSA> owned,List<SecurityKey> keys,long started) : IDisposable
{
    internal IReadOnlyCollection<SecurityKey> Keys => keys;
    internal long Started => started;
    internal bool IsFresh => Stopwatch.GetElapsedTime(started)<TimeSpan.FromSeconds(5);
    public void Dispose() { foreach (var key in owned) key.Dispose(); }
}

// Independent receiver implementation. Production never accepts a custom CA
// from request data or the Testing-only loopback fixture option.
internal sealed class ReceiverJwksClient : IDisposable
{
    private readonly Uri endpoint;
    private readonly System.Net.IPNetwork[] privateNetworks;
    private readonly IPAddress? loopback;
    private readonly X509Certificate2? fixtureRoot;
    internal ReceiverJwksClient(string value,string? privateRanges,string? testRoot,IHostEnvironment environment)
    {
        if (!OperatingSystem.IsLinux() || !Uri.TryCreate(value,UriKind.Absolute,out var uri) || uri.Scheme!=Uri.UriSchemeHttps || uri.UserInfo.Length!=0 || uri.Fragment.Length!=0 || uri.Query.Length!=0 ||
            value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c=='\\')) throw new ArgumentException();
        endpoint=uri; privateNetworks=ReceiverGateClient.ParsePrivateNetworks(privateRanges);
        var isLoopback=IPAddress.TryParse(uri.Host,out var address) && IPAddress.IsLoopback(address);
        if (isLoopback && !environment.IsEnvironment("Testing")) throw new ArgumentException();
        loopback=isLoopback ? address : null;
        if (!string.IsNullOrEmpty(testRoot))
        {
            if (!isLoopback || !environment.IsEnvironment("Testing") || !Path.IsPathFullyQualified(testRoot) || new FileInfo(testRoot).Length is <1 or >8192) throw new ArgumentException();
            fixtureRoot=X509Certificate2.CreateFromPem(File.ReadAllText(testRoot));
        }
    }

    internal async Task<ReceiverJwksEvidence?> FetchAsync(CancellationToken ct)
    {
        var started=Stopwatch.GetTimestamp(); var owned=new List<RSA>(); var keys=new List<SecurityKey>();
        try
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var chain=new X509ChainPolicy { DisableCertificateDownloads=true,RevocationMode=fixtureRoot is null ? X509RevocationMode.Offline : X509RevocationMode.NoCheck,
                VerificationFlags=X509VerificationFlags.NoFlag,ApplicationPolicy={new Oid("1.3.6.1.5.5.7.3.1")} };
            if (fixtureRoot is not null) { chain.TrustMode=X509ChainTrustMode.CustomRootTrust; chain.CustomTrustStore.Add(fixtureRoot); }
            using var handler=new SocketsHttpHandler {
                AllowAutoRedirect=false,UseProxy=false,UseCookies=false,ActivityHeadersPropagator=null,MaxResponseHeadersLength=16,PooledConnectionLifetime=TimeSpan.Zero,
                SslOptions=new SslClientAuthenticationOptions { CertificateChainPolicy=chain,AllowTlsResume=false },
                ConnectCallback=async (context,cancel) => {
                    if (!string.Equals(context.DnsEndPoint.Host,endpoint.IdnHost,StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port!=endpoint.Port) throw new InvalidOperationException();
                    var addresses=IPAddress.TryParse(endpoint.Host,out var literal) ? [literal] : await Dns.GetHostAddressesAsync(endpoint.IdnHost,cancel);
                    if (addresses.Length is <1 or >64 || addresses.Any(address => !ReceiverGateClient.Allowed(address,privateNetworks,loopback))) throw new InvalidOperationException();
                    var socket=new Socket(addresses[0].AddressFamily,SocketType.Stream,ProtocolType.Tcp);
                    try { await socket.ConnectAsync(new IPEndPoint(addresses[0],endpoint.Port),cancel); return new NetworkStream(socket,ownsSocket:true); }
                    catch { socket.Dispose(); throw; }
                }
            };
            using var http=new HttpClient(handler) { Timeout=Timeout.InfiniteTimeSpan };
            using var response=await http.GetAsync(endpoint,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if (response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentLength>65536 || !ValidContentType(response.Content.Headers)) return null;
            await using var stream=await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer=new MemoryStream(); var chunk=new byte[4096];
            try
            {
                int count; while ((count=await stream.ReadAsync(chunk,deadline.Token))!=0) { if (buffer.Length+count>65536) return null; buffer.Write(chunk,0,count); }
                if (!buffer.TryGetBuffer(out var held)) return null;
                using var json=JsonDocument.Parse(held.AsMemory(0,(int)buffer.Length),new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
                var root=json.RootElement;
                if (root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("keys",out var array) || array.ValueKind!=JsonValueKind.Array || array.GetArrayLength() is <1 or >32) return null;
                var ids=new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in array.EnumerateArray())
                {
                    if (item.ValueKind!=JsonValueKind.Object || !item.TryGetProperty("kid",out var kid) || kid.ValueKind!=JsonValueKind.String || kid.GetString() is not { Length:>0 and <=256 } id || !ids.Add(id) ||
                        !item.TryGetProperty("kty",out var type) || type.ValueKind!=JsonValueKind.String || new[] { "d","p","q","dp","dq","qi","oth" }.Any(name => item.TryGetProperty(name,out _))) return null;
                    if (!type.ValueEquals("RSA")) continue;
                    if ((item.TryGetProperty("alg",out var alg) && (alg.ValueKind!=JsonValueKind.String || !alg.ValueEquals("RS256"))) ||
                        (item.TryGetProperty("use",out var use) && (use.ValueKind!=JsonValueKind.String || !use.ValueEquals("sig")))) continue;
                    if (item.TryGetProperty("key_ops",out var operations) && (operations.ValueKind!=JsonValueKind.Array || operations.GetArrayLength()!=1 || !operations[0].ValueEquals("verify"))) return null;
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
                if (keys.Count==0 || Stopwatch.GetElapsedTime(started)>=TimeSpan.FromSeconds(5)) return null;
                var result=new ReceiverJwksEvidence(owned,keys,started); owned=[]; return result;
            }
            finally { CryptographicOperations.ZeroMemory(chunk); if (buffer.TryGetBuffer(out var held)) CryptographicOperations.ZeroMemory(held.AsSpan()); }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or InvalidOperationException or SocketException or ArgumentException or JsonException or CryptographicException or FormatException) { return null; }
        finally { foreach (var key in owned) key.Dispose(); }
    }
    private static byte[] Decode(JsonElement item,string name,int min,int max)
    {
        if (!item.TryGetProperty(name,out var value) || value.ValueKind!=JsonValueKind.String || value.GetString() is not { Length:>0 and <=2048 } text) throw new InvalidDataException();
        var bytes=Base64UrlEncoder.DecodeBytes(text);
        if (bytes.Length<min || bytes.Length>max || Base64UrlEncoder.Encode(bytes)!=text) { CryptographicOperations.ZeroMemory(bytes); throw new InvalidDataException(); }
        return bytes;
    }
    private static bool ValidContentType(HttpContentHeaders headers)
    {
        if (!headers.NonValidated.TryGetValues("Content-Type",out var raw) || raw.Count!=1 || !MediaTypeHeaderValue.TryParse(raw.First(),out var media)) return false;
        return string.Equals(media.MediaType,"application/json",StringComparison.OrdinalIgnoreCase) && media.Parameters.All(p => string.Equals(p.Name,"charset",StringComparison.OrdinalIgnoreCase)) &&
            media.Parameters.Count<=1 && (media.CharSet is null || string.Equals(media.CharSet.Trim('"'),"utf-8",StringComparison.OrdinalIgnoreCase));
    }
    public void Dispose() => fixtureRoot?.Dispose();
}
