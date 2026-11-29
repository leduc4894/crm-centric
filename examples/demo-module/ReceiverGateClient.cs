using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

internal enum ReceiverGateResult { Allow,Deny,Unavailable }
internal sealed class ReceiverGateEvidence(Guid run,string requestHash,long expires,long started)
{
    private int state;
    internal bool TryTake(Guid actualRun,string actualHash)
    {
        if (Interlocked.CompareExchange(ref state,1,0)!=0) return false;
        if (actualRun==run && actualHash==requestHash && Fresh() && Interlocked.CompareExchange(ref state,2,1)==1 && Fresh()) return true;
        Interlocked.Exchange(ref state,3); return false;
    }
    private bool Fresh() => DateTimeOffset.UtcNow.ToUnixTimeSeconds()<expires && Stopwatch.GetElapsedTime(started)<TimeSpan.FromSeconds(5);
    internal bool IsFreshForCommit => Volatile.Read(ref state)==2 && Fresh();
    internal void Close() => Interlocked.Exchange(ref state,3);
    public override string ToString() => nameof(ReceiverGateEvidence);
}
internal sealed record ReceiverGateCheck(ReceiverGateResult Result,ReceiverGateEvidence? Evidence)
{
    public override string ToString() => nameof(ReceiverGateCheck);
}

// The caller must use a fresh check for every new effect and independently
// enforce identity, ownership, expiry and local atomic idempotency. An allow is
// never cached and does not authorize different bytes or a different request.
internal sealed class ReceiverGateClient : IDisposable
{
    private readonly HttpClient client;
    private readonly X509Certificate2 certificate;
    private readonly X509Certificate2? fixtureRoot;
    private readonly Uri endpoint;
    private readonly Uri actionEndpoint;
    private ReceiverGateClient(HttpClient client,X509Certificate2 certificate,X509Certificate2? fixtureRoot,Uri endpoint,Uri actionEndpoint)
    { this.client=client; this.certificate=certificate; this.fixtureRoot=fixtureRoot; this.endpoint=endpoint; this.actionEndpoint=actionEndpoint; }

    internal static ReceiverGateClient? Load(IConfiguration configuration,IHostEnvironment environment)
    {
        string[] names=["Url","ActionEndpoint","ClientCertificateFile","ClientCertificatePasswordFile"];
        var values=names.Select(name => configuration["DemoModule:Gate:"+name]).ToArray();
        if (values.All(string.IsNullOrEmpty)) return null;
        if (values.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException();
        var endpoint=Target(values[0]!,"/api/v1/integrations/authorization-checks");
        var action=Target(values[1]!,"/api/v1/actions/echo");
        var pfxPath=values[2]!; var passwordPath=values[3]!;
        RequirePrivateFile(pfxPath,65536); RequirePrivateFile(passwordPath,1024);
        var passwordBytes=ReadBounded(passwordPath,1024); byte[]? pfxBytes=null;
        char[]? password=null; X509Certificate2? certificate=null,root=null;
        try
        {
            pfxBytes=ReadBounded(pfxPath,65536);
            password=new UTF8Encoding(false,true).GetChars(passwordBytes);
            if (password.Length==0 || password.Any(char.IsControl)) throw new ArgumentException();
            certificate=X509CertificateLoader.LoadPkcs12(pfxBytes,password,X509KeyStorageFlags.EphemeralKeySet);
            if (!certificate.HasPrivateKey || DateTime.UtcNow<certificate.NotBefore.ToUniversalTime() || DateTime.UtcNow>=certificate.NotAfter.ToUniversalTime()) throw new ArgumentException();
            var isLoopback=IPAddress.TryParse(endpoint.Host,out var endpointIp) && IPAddress.IsLoopback(endpointIp);
            var testLoopback=environment.IsEnvironment("Testing") && isLoopback;
            var rootPath=configuration["DemoModule:Gate:TestServerRootFile"];
            if (!string.IsNullOrEmpty(rootPath))
            {
                if (!testLoopback || !Path.IsPathFullyQualified(rootPath) || new FileInfo(rootPath).Length is <1 or >8192) throw new ArgumentException();
                var rootBytes=ReadBounded(rootPath,8192);
                try { root=X509Certificate2.CreateFromPem(new UTF8Encoding(false,true).GetString(rootBytes)); }
                finally { CryptographicOperations.ZeroMemory(rootBytes); }
            }
            if (isLoopback && !testLoopback) throw new ArgumentException();
            var privateRanges=ParsePrivateNetworks(configuration["DemoModule:Gate:PrivateNetworks"]);
            var chain=new X509ChainPolicy { DisableCertificateDownloads=true,RevocationMode=root is null ? X509RevocationMode.Offline : X509RevocationMode.NoCheck,
                VerificationFlags=X509VerificationFlags.NoFlag,ApplicationPolicy={new Oid("1.3.6.1.5.5.7.3.1")} };
            if (root is not null) { chain.TrustMode=X509ChainTrustMode.CustomRootTrust; chain.CustomTrustStore.Add(root); }
            var handler=new SocketsHttpHandler {
                AllowAutoRedirect=false,UseProxy=false,UseCookies=false,ActivityHeadersPropagator=null,MaxResponseHeadersLength=16,
                PooledConnectionLifetime=TimeSpan.Zero,
                SslOptions=new SslClientAuthenticationOptions { ClientCertificates=new X509CertificateCollection { certificate },CertificateChainPolicy=chain,AllowTlsResume=false },
                ConnectCallback=async (context,ct) => {
                    if (!string.Equals(context.DnsEndPoint.Host,endpoint.IdnHost,StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port!=endpoint.Port) throw new InvalidOperationException();
                    var addresses=IPAddress.TryParse(endpoint.Host,out var literal) ? [literal] : await Dns.GetHostAddressesAsync(endpoint.IdnHost,ct);
                    if (addresses.Length is <1 or >64 || addresses.Any(address => !Allowed(address,privateRanges,testLoopback ? endpointIp : null))) throw new InvalidOperationException();
                    var socket=new Socket(addresses[0].AddressFamily,SocketType.Stream,ProtocolType.Tcp);
                    try { await socket.ConnectAsync(new IPEndPoint(addresses[0],endpoint.Port),ct); return new NetworkStream(socket,ownsSocket:true); }
                    catch { socket.Dispose(); throw; }
                }
            };
            var result=new ReceiverGateClient(new HttpClient(handler) { Timeout=Timeout.InfiniteTimeSpan },certificate,root,endpoint,action);
            certificate=null; root=null; return result;
        }
        finally { CryptographicOperations.ZeroMemory(passwordBytes); if (pfxBytes is not null) CryptographicOperations.ZeroMemory(pfxBytes); if (password is not null) Array.Clear(password); certificate?.Dispose(); root?.Dispose(); }
    }

    internal bool MatchesActionEndpoint(HttpRequest request,bool loopbackFixture)
    {
        if (request.QueryString.HasValue || request.PathBase.HasValue || request.Path!="/api/v1/actions/echo") return false;
        if (loopbackFixture) return true;
        var authority=request.Host.Value;
        if (!request.IsHttps || string.IsNullOrEmpty(authority) || authority.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '@' or '/' or '\\' or '?' or '#') ||
            !Uri.TryCreate("https://"+authority+"/",UriKind.Absolute,out var actual) || actual.UserInfo.Length!=0) return false;
        return string.Equals(actual.IdnHost,actionEndpoint.IdnHost,StringComparison.OrdinalIgnoreCase) && actual.Port==actionEndpoint.Port;
    }

    internal async Task<ReceiverGateCheck> CheckAsync(Guid run,string requestHash,string token,CancellationToken ct)
    {
        var certificateNow=DateTime.UtcNow;
        if (run==Guid.Empty || requestHash.Length!=64 || requestHash.Any(c => c is not (>= 'a' and <= 'f' or >= '0' and <= '9')) ||
            string.IsNullOrEmpty(token) || token.Length>16384 || certificateNow<certificate.NotBefore.ToUniversalTime() ||
            certificateNow>=certificate.NotAfter.ToUniversalTime()) return new(ReceiverGateResult.Unavailable,null);
        var check=Guid.NewGuid(); var started=Stopwatch.GetTimestamp();
        var payload=JsonSerializer.SerializeToUtf8Bytes(new { checkId=check.ToString("D"),actionRunId=run.ToString("D"),actionId="demo.echo.v1",actionEndpoint=actionEndpoint.OriginalString,requestHash,token });
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,endpoint);
            request.Content=new ByteArrayContent(payload); request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if (response.StatusCode!=HttpStatusCode.OK || response.Headers.CacheControl is not { NoStore:true,Public:false,MaxAge:null,SharedMaxAge:null } ||
                !response.Content.Headers.TryGetValues("Content-Type",out var types) || types.Count()!=1 ||
                !MediaTypeHeaderValue.TryParse(types.Single(),out var media) || !string.Equals(media.MediaType,"application/json",StringComparison.OrdinalIgnoreCase) ||
                media.Parameters.Count>1 || media.Parameters.Any(parameter => !string.Equals(parameter.Name,"charset",StringComparison.OrdinalIgnoreCase) || !string.Equals(parameter.Value?.Trim('"'),"utf-8",StringComparison.OrdinalIgnoreCase)) ||
                response.Content.Headers.ContentLength>4096) return new(ReceiverGateResult.Unavailable,null);
            await using var stream=await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer=new MemoryStream(); var chunk=new byte[1024];
            try
            {
                int count;
                while ((count=await stream.ReadAsync(chunk,deadline.Token))!=0) { if (buffer.Length+count>4096) return new(ReceiverGateResult.Unavailable,null); buffer.Write(chunk,0,count); }
                if (!buffer.TryGetBuffer(out var bytes)) return new(ReceiverGateResult.Unavailable,null);
                using var json=JsonDocument.Parse(bytes.AsMemory(0,(int)buffer.Length),new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=4 });
                var root=json.RootElement;
                if (root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("checkId",out var returned) || returned.ValueKind!=JsonValueKind.String || !returned.ValueEquals(check.ToString("D")) ||
                    !root.TryGetProperty("decision",out var decision) || decision.ValueKind!=JsonValueKind.String ||
                    !root.TryGetProperty("expiresAt",out var expiry) || expiry.ValueKind!=JsonValueKind.Number || !expiry.TryGetInt64(out var expires)) return new(ReceiverGateResult.Unavailable,null);
                var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var certificateExpiry=new DateTimeOffset(certificate.NotAfter.ToUniversalTime()).ToUnixTimeSeconds();
                if (expires<=now || expires>now+5 || certificateExpiry<=now || Stopwatch.GetElapsedTime(started)>=TimeSpan.FromSeconds(5)) return new(ReceiverGateResult.Unavailable,null);
                if (decision.ValueEquals("allow") && root.GetPropertyCount()==3) return new(ReceiverGateResult.Allow,new ReceiverGateEvidence(run,requestHash,Math.Min(expires,certificateExpiry),started));
                if (decision.ValueEquals("deny") && root.GetPropertyCount()==5 && root.TryGetProperty("reason",out var reason) && reason.ValueKind==JsonValueKind.String && reason.ValueEquals("INTEGRATION_AUTH_DENIED") &&
                    root.TryGetProperty("correlationId",out var correlation) && correlation.ValueKind==JsonValueKind.String && Guid.TryParseExact(correlation.GetString(),"D",out var id) && id!=Guid.Empty && correlation.ValueEquals(id.ToString("D"))) return new(ReceiverGateResult.Deny,null);
                return new(ReceiverGateResult.Unavailable,null);
            }
            finally { CryptographicOperations.ZeroMemory(chunk); if (buffer.TryGetBuffer(out var held)) CryptographicOperations.ZeroMemory(held.AsSpan()); }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidOperationException or OperationCanceledException or ArgumentException or CryptographicException)
        { return new(ReceiverGateResult.Unavailable,null); }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    private static Uri Target(string input,string requiredPath)
    {
        if (input.Length>2048 || !input.StartsWith("https://",StringComparison.Ordinal) || input.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c=='\\') ||
            !Uri.TryCreate(input,UriKind.Absolute,out var uri) || uri.UserInfo.Length!=0 || uri.Query.Length!=0 || uri.Fragment.Length!=0 || uri.AbsolutePath!=requiredPath ||
            !input.EndsWith(requiredPath,StringComparison.Ordinal)) throw new ArgumentException();
        var authority=input.AsSpan("https://".Length); var slash=authority.IndexOf('/');
        if (slash<1 || authority[..slash].Contains('@')) throw new ArgumentException();
        return uri;
    }
    private static void RequirePrivateFile(string path,int limit)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(path) || new FileInfo(path).Length is <1 || new FileInfo(path).Length>limit) throw new ArgumentException();
        var mode=File.GetUnixFileMode(path);
        if ((mode & (UnixFileMode.GroupRead|UnixFileMode.GroupWrite|UnixFileMode.GroupExecute|UnixFileMode.OtherRead|UnixFileMode.OtherWrite|UnixFileMode.OtherExecute))!=0) throw new ArgumentException();
    }
    private static byte[] ReadBounded(string path,int limit)
    {
        using var input=File.OpenRead(path); var buffer=new byte[limit+1]; var count=0;
        try { int read; while (count<buffer.Length && (read=input.Read(buffer,count,buffer.Length-count))!=0) count+=read; if (count==0 || count>limit) throw new ArgumentException(); return buffer.AsSpan(0,count).ToArray(); }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
    internal static System.Net.IPNetwork[] ParsePrivateNetworks(string? text)
    {
        System.Net.IPNetwork[] roots=[System.Net.IPNetwork.Parse("10.0.0.0/8"),System.Net.IPNetwork.Parse("172.16.0.0/12"),System.Net.IPNetwork.Parse("192.168.0.0/16"),System.Net.IPNetwork.Parse("fc00::/7")];
        if (string.IsNullOrWhiteSpace(text)) return [];
        var parts=text.Split(','); if (parts.Length>256) throw new ArgumentException();
        var networks=parts.Select(System.Net.IPNetwork.Parse).ToArray();
        if (networks.Any(network => !roots.Any(root => network.PrefixLength>=root.PrefixLength && root.Contains(network.BaseAddress)))) throw new ArgumentException();
        return networks;
    }
    internal static bool Allowed(IPAddress address,System.Net.IPNetwork[] privateRanges,IPAddress? fixtureLoopback)
    {
        if (address.IsIPv4MappedToIPv6) address=address.MapToIPv4();
        if (fixtureLoopback is not null && address.Equals(fixtureLoopback)) return true;
        string[] reserved=["0.0.0.0/8","100.64.0.0/10","127.0.0.0/8","169.254.0.0/16","168.63.129.16/32","192.0.0.0/24","192.0.2.0/24","192.88.99.0/24","198.18.0.0/15","198.51.100.0/24","203.0.113.0/24","224.0.0.0/4","240.0.0.0/4","fd00:ec2::254/128","fd20:ce::254/128","2001::/23","2001:db8::/32","2002::/16","3fff::/20"];
        if (reserved.Select(System.Net.IPNetwork.Parse).Any(range => range.Contains(address))) return false;
        string[] privateRoots=["10.0.0.0/8","172.16.0.0/12","192.168.0.0/16","fc00::/7"];
        if (privateRoots.Select(System.Net.IPNetwork.Parse).Any(range => range.Contains(address))) return privateRanges.Any(range => range.Contains(address));
        return address.AddressFamily==AddressFamily.InterNetwork || (address.AddressFamily==AddressFamily.InterNetworkV6 && System.Net.IPNetwork.Parse("2000::/3").Contains(address));
    }
    public void Dispose() { client.Dispose(); certificate.Dispose(); fixtureRoot?.Dispose(); }
}
