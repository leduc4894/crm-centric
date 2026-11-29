using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Platform.Infrastructure.Integration;

public sealed class IntegrationIntrospectionException(string reason,Guid correlationId) : Exception(reason)
{
    public string Reason { get; }=reason;
    public Guid CorrelationId { get; }=correlationId;
}

public sealed class IntegrationIntrospectionPayload : IDisposable
{
    private byte[]? bytes;
    private readonly long received=Stopwatch.GetTimestamp();
    internal IntegrationIntrospectionPayload(byte[] bytes) => this.bytes=bytes;
    public ReadOnlyMemory<byte> Bytes => bytes ?? throw new ObjectDisposedException(nameof(IntegrationIntrospectionPayload));
    // The gate must still recheck current operator policy, trusted time,
    // token/receiver binding and revocation in its final transaction.
    public bool IsFresh => bytes is not null && Stopwatch.GetElapsedTime(received)<TimeSpan.FromSeconds(5);
    public void Dispose() { var value=Interlocked.Exchange(ref bytes,null); if (value is not null) CryptographicOperations.ZeroMemory(value); }
    public override string ToString() => nameof(IntegrationIntrospectionPayload);
}

// Unregistered transport. Inputs must originate from an authenticated operator
// profile and a previously signature-verified token. No response is an allow.
// The caller must disable external request/body/header instrumentation and
// recheck the profile revision under the final authorization transaction.
public sealed class IntegrationIntrospectionClient : IDisposable
{
    private readonly Uri endpoint;
    private readonly FetchPolicy policy;
    private readonly Func<string,CancellationToken,Task<IPAddress[]>> resolve;
    private readonly X509Certificate2? trustRoot;
    private readonly bool strictRevocation;

    public IntegrationIntrospectionClient(Uri endpoint,IReadOnlyCollection<string> operatorOrigins,IReadOnlyCollection<IPNetwork> privateNetworks,
        Func<string,CancellationToken,Task<IPAddress[]>> resolve) : this(endpoint,operatorOrigins,privateNetworks,resolve,null,true) { }

    // The custom root is a test seam only; production uses the system trust store.
    internal IntegrationIntrospectionClient(Uri endpoint,IReadOnlyCollection<string> operatorOrigins,IReadOnlyCollection<IPNetwork> privateNetworks,
        Func<string,CancellationToken,Task<IPAddress[]>> resolve,X509Certificate2? trustRoot,bool strictRevocation=false)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(endpoint); ArgumentNullException.ThrowIfNull(operatorOrigins); ArgumentNullException.ThrowIfNull(privateNetworks); ArgumentNullException.ThrowIfNull(resolve);
            if (trustRoot is null) strictRevocation=true;
            if (strictRevocation && !OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) throw new ArgumentException();
            if (endpoint.OriginalString.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || endpoint.OriginalString.Contains('#') || privateNetworks.Count>256)
                throw new ArgumentException();
            var origins=InstallationEgressPolicyProfile.Validate(operatorOrigins);
            if (!origins.Contains(InstallationManifestProjection.Origin(endpoint),StringComparer.Ordinal)) throw new ArgumentException();
            IPNetwork[] privateRanges=[IPNetwork.Parse("10.0.0.0/8"),IPNetwork.Parse("172.16.0.0/12"),IPNetwork.Parse("192.168.0.0/16"),IPNetwork.Parse("fc00::/7")];
            if (privateNetworks.Any(network => !privateRanges.Any(range => network.PrefixLength>=range.PrefixLength && range.Contains(network.BaseAddress)))) throw new ArgumentException();
            policy=new FetchPolicy(endpoint,operatorPrivateNetworks:privateNetworks); policy.Validate(endpoint);
            this.endpoint=endpoint; this.resolve=resolve; this.trustRoot=trustRoot; this.strictRevocation=strictRevocation;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or ManifestFetchException)
        { throw new ArgumentException("INTEGRATION_AUTH_CONFIGURATION_INVALID"); }
    }

    public async Task<IntegrationIntrospectionPayload> IntrospectAsync(string token,ReadOnlyMemory<byte> expectedTokenHash,string clientId,ReadOnlyMemory<byte> clientSecret,Guid correlation,CancellationToken ct)
    {
        if (correlation==Guid.Empty) correlation=Guid.NewGuid();
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length>4096 || clientSecret.Length is <1 or >4096 ||
            string.IsNullOrEmpty(token) || token.Length>16384 || token.Count(c => c=='.')!=2 ||
            token.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) || expectedTokenHash.Length!=32)
            throw new IntegrationIntrospectionException("INTEGRATION_AUTH_UNAVAILABLE",correlation);
        var tokenBytes=Encoding.ASCII.GetBytes(token); byte[]? digest=null,idBytes=null,encodedId=null,encodedSecret=null,basicBytes=null,form=null;
        try
        {
            digest=SHA256.HashData(tokenBytes);
            if (!CryptographicOperations.FixedTimeEquals(digest,expectedTokenHash.Span)) throw new IntegrationIntrospectionException("INTEGRATION_AUTH_UNAVAILABLE",correlation);
            idBytes=Encoding.UTF8.GetBytes(clientId); encodedId=FormEncode(idBytes); encodedSecret=FormEncode(clientSecret.Span);
            basicBytes=new byte[encodedId.Length+1+encodedSecret.Length]; encodedId.CopyTo(basicBytes,0); basicBytes[encodedId.Length]=(byte)':'; encodedSecret.CopyTo(basicBytes,encodedId.Length+1);
            form=new byte[6+tokenBytes.Length]; "token="u8.CopyTo(form); tokenBytes.CopyTo(form,6);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(5));
            using var handler=new SocketsHttpHandler
            {
                AllowAutoRedirect=false,UseProxy=false,UseCookies=false,ActivityHeadersPropagator=null,MaxResponseHeadersLength=16,
                ConnectCallback=async (context,cancel) =>
                {
                    if (!string.Equals(context.DnsEndPoint.Host,endpoint.IdnHost,StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port!=endpoint.Port)
                        throw new InvalidOperationException("INTEGRATION_AUTH_UNAVAILABLE");
                    var answers=IPAddress.TryParse(endpoint.Host,out var literal) ? [literal] : await resolve(endpoint.IdnHost,cancel);
                    if (answers.Length==0 || answers.Any(address => !policy.Allows(address))) throw new InvalidOperationException("INTEGRATION_AUTH_UNAVAILABLE");
                    var socket=new Socket(answers[0].AddressFamily,SocketType.Stream,ProtocolType.Tcp);
                    try { await socket.ConnectAsync(new IPEndPoint(answers[0],endpoint.Port),cancel); return new NetworkStream(socket,ownsSocket:true); }
                    catch { socket.Dispose(); throw; }
                },
                SslOptions=new SslClientAuthenticationOptions
                {
                    CertificateChainPolicy=new X509ChainPolicy
                    {
                        DisableCertificateDownloads=true,ApplicationPolicy={new Oid("1.3.6.1.5.5.7.3.1")},
                        RevocationMode=strictRevocation ? X509RevocationMode.Offline : X509RevocationMode.NoCheck,
                        VerificationFlags=X509VerificationFlags.NoFlag
                    }
                }
            };
            if (trustRoot is not null)
            {
                handler.SslOptions.CertificateChainPolicy.TrustMode=X509ChainTrustMode.CustomRootTrust;
                handler.SslOptions.CertificateChainPolicy.CustomTrustStore.Add(trustRoot);
            }
            using var http=new HttpClient(handler) { Timeout=Timeout.InfiniteTimeSpan };
            using var request=new HttpRequestMessage(HttpMethod.Post,endpoint);
            request.Headers.Authorization=new AuthenticationHeaderValue("Basic",Convert.ToBase64String(basicBytes));
            request.Content=new ByteArrayContent(form); request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/x-www-form-urlencoded");
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if ((int)response.StatusCode!=200 || !ValidContentType(response.Content.Headers) || response.Content.Headers.ContentLength>16384)
                throw new InvalidDataException();
            await using var stream=await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer=new MemoryStream(); var chunk=new byte[1024];
            try
            {
                int count; while ((count=await stream.ReadAsync(chunk,deadline.Token))!=0)
                {
                    if (buffer.Length+count>16384) throw new InvalidDataException();
                    buffer.Write(chunk,0,count);
                }
                return new(buffer.ToArray());
            }
            finally { CryptographicOperations.ZeroMemory(chunk); if (buffer.TryGetBuffer(out var held)) CryptographicOperations.ZeroMemory(held.AsSpan()); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (IntegrationIntrospectionException) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or InvalidOperationException or SocketException or ArgumentException)
        { throw new IntegrationIntrospectionException("INTEGRATION_AUTH_UNAVAILABLE",correlation); }
        finally
        {
            CryptographicOperations.ZeroMemory(tokenBytes);
            if (digest is not null) CryptographicOperations.ZeroMemory(digest); if (idBytes is not null) CryptographicOperations.ZeroMemory(idBytes);
            if (encodedId is not null) CryptographicOperations.ZeroMemory(encodedId); if (encodedSecret is not null) CryptographicOperations.ZeroMemory(encodedSecret);
            if (basicBytes is not null) CryptographicOperations.ZeroMemory(basicBytes); if (form is not null) CryptographicOperations.ZeroMemory(form);
        }
    }

    private static bool ValidContentType(HttpContentHeaders headers)
    {
        if (!headers.NonValidated.TryGetValues("Content-Type",out var raw) || raw.Count!=1 || !MediaTypeHeaderValue.TryParse(raw.First(),out var media)) return false;
        return string.Equals(media.MediaType,"application/json",StringComparison.OrdinalIgnoreCase) &&
            media.Parameters.All(p => string.Equals(p.Name,"charset",StringComparison.OrdinalIgnoreCase)) &&
            media.Parameters.Count(p => string.Equals(p.Name,"charset",StringComparison.OrdinalIgnoreCase))<=1 &&
            (media.CharSet is null || string.Equals(media.CharSet.Trim('"'),"utf-8",StringComparison.OrdinalIgnoreCase));
    }
    private static byte[] FormEncode(ReadOnlySpan<byte> source)
    {
        using var output=new MemoryStream();
        foreach (var value in source)
        {
            if (value is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~') output.WriteByte(value);
            else { output.WriteByte((byte)'%'); output.WriteByte((byte)"0123456789ABCDEF"[value>>4]); output.WriteByte((byte)"0123456789ABCDEF"[value&15]); }
        }
        var result=output.ToArray(); if (output.TryGetBuffer(out var held)) CryptographicOperations.ZeroMemory(held.AsSpan()); return result;
    }
    public void Dispose() { }
}
