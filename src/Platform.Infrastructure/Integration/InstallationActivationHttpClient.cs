using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Platform.Infrastructure.Integration;

internal sealed class InstallationActivationResponse : IDisposable
{
    private byte[]? bytes;
    internal InstallationActivationResponse(byte[] bytes) => this.bytes=bytes;
    internal ReadOnlyMemory<byte> Bytes => bytes ?? throw new ObjectDisposedException(nameof(InstallationActivationResponse));
    public void Dispose() { var value=Interlocked.Exchange(ref bytes,null); if (value is not null) CryptographicOperations.ZeroMemory(value); }
    public override string ToString() => nameof(InstallationActivationResponse);
}

// Internal, unregistered HTTPS boundary. It does not verify the response MAC,
// consume a challenge or activate an installation. Caller must enforce those
// effects with current proof in the same guarded database transaction.
internal sealed class InstallationActivationHttpClient : IDisposable
{
    private readonly X509Certificate2? trustRoot;
    internal InstallationActivationHttpClient(X509Certificate2? trustRoot=null) => this.trustRoot=trustRoot;

    internal async Task<InstallationActivationResponse> ChallengeAsync(InstallationActivationCapabilityClient connector,InstallationActivationCapabilityAttempt permit,
        IssuedInstallationChallenge challenge,CancellationToken ct)
    {
        if (permit.Kind!="challenge" || permit.Installation!=challenge.InstallationId || permit.Target.AbsolutePath!="/.well-known/crm-installation-challenge" || permit.Target.Query.Length!=0)
            throw new BootstrapProcessingException("INSTALL_PERMIT_TARGET_INVALID",permit.Correlation,new InvalidOperationException());
        var body=InstallationChallengeRequest.Serialize(challenge);
        try { return await SendAsync(permit.Target,permit.Correlation,token=>connector.ConnectAsync(permit,token),HttpMethod.Post,body,ct); }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    internal async Task<bool> HealthAsync(InstallationActivationCapabilityClient connector,InstallationActivationCapabilityAttempt permit,CancellationToken ct)
    {
        if (permit.Kind!="health") throw new BootstrapProcessingException("INSTALL_PERMIT_TARGET_INVALID",permit.Correlation,new InvalidOperationException());
        using var result=await SendAsync(permit.Target,permit.Correlation,token=>connector.ConnectAsync(permit,token),HttpMethod.Get,null,ct);
        return InstallationHealthVerifier.IsHealthy(200,"application/json",result.Bytes);
    }

    internal Task<InstallationActivationResponse> SendBoundHealthAsync(Uri target,Guid correlation,Func<CancellationToken,Task<Stream>> connect,CancellationToken ct)
        => SendAsync(target,correlation,connect,HttpMethod.Get,null,ct);

    internal async Task<InstallationActivationResponse> SendBoundChallengeAsync(Uri target,Guid correlation,IssuedInstallationChallenge challenge,
        Func<CancellationToken,Task<Stream>> connect,CancellationToken ct)
    {
        var body=InstallationChallengeRequest.Serialize(challenge);
        try { return await SendAsync(target,correlation,connect,HttpMethod.Post,body,ct); }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    private async Task<InstallationActivationResponse> SendAsync(Uri target,Guid correlation,Func<CancellationToken,Task<Stream>> connect,HttpMethod method,byte[]? body,CancellationToken ct)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var handler=new SocketsHttpHandler
        {
            AllowAutoRedirect=false,UseProxy=false,UseCookies=false,ActivityHeadersPropagator=null,MaxResponseHeadersLength=16,
            ConnectCallback=(context,token) =>
            {
                if (!string.Equals(context.DnsEndPoint.Host,target.IdnHost,StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port!=target.Port)
                    throw new InvalidOperationException("INSTALL_PERMIT_TARGET_INVALID");
                return new ValueTask<Stream>(connect(token));
            },
            SslOptions=new SslClientAuthenticationOptions
            {
                CertificateChainPolicy=new X509ChainPolicy
                {
                    DisableCertificateDownloads=true,
                    ApplicationPolicy={ new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1") },
                    RevocationMode=X509RevocationMode.Offline,
                    VerificationFlags=X509VerificationFlags.IgnoreEndRevocationUnknown |
                        X509VerificationFlags.IgnoreCertificateAuthorityRevocationUnknown | X509VerificationFlags.IgnoreRootRevocationUnknown
                }
            }
        };
        if (trustRoot is not null)
        {
            handler.SslOptions.CertificateChainPolicy.TrustMode=X509ChainTrustMode.CustomRootTrust;
            handler.SslOptions.CertificateChainPolicy.CustomTrustStore.Add(trustRoot);
        }
        using var client=new HttpClient(handler) { Timeout=Timeout.InfiniteTimeSpan };
        using var request=new HttpRequestMessage(method,target);
        if (body is not null) { request.Content=new ByteArrayContent(body); request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json"); }
        try
        {
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if ((int)response.StatusCode!=200 || !ValidContentType(response.Content.Headers) || response.Content.Headers.ContentLength>4096)
                throw new InvalidDataException("INSTALL_RESPONSE_INVALID");
            await using var stream=await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer=new MemoryStream(); var chunk=new byte[1024];
            try
            {
                int count;
                while ((count=await stream.ReadAsync(chunk,deadline.Token))!=0)
                {
                    if (buffer.Length+count>4096) throw new InvalidDataException("INSTALL_RESPONSE_INVALID");
                    buffer.Write(chunk,0,count);
                }
                return new(buffer.ToArray());
            }
            finally { CryptographicOperations.ZeroMemory(chunk); if (buffer.TryGetBuffer(out var held)) CryptographicOperations.ZeroMemory(held.AsSpan()); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or InvalidOperationException)
        { throw new BootstrapProcessingException(method==HttpMethod.Post ? "INSTALL_CHALLENGE_UNAVAILABLE" : "INSTALL_HEALTH_UNAVAILABLE",correlation,error); }
    }

    private static bool ValidContentType(HttpContentHeaders headers)
    {
        if (!headers.NonValidated.TryGetValues("Content-Type",out var raw) || raw.Count!=1 ||
            !MediaTypeHeaderValue.TryParse(raw.First(),out var media)) return false;
        return string.Equals(media.MediaType,"application/json",StringComparison.OrdinalIgnoreCase) &&
            media.Parameters.All(p => string.Equals(p.Name,"charset",StringComparison.OrdinalIgnoreCase)) &&
            media.Parameters.Count(p => string.Equals(p.Name,"charset",StringComparison.OrdinalIgnoreCase))<=1 &&
            (media.CharSet is null || string.Equals(media.CharSet.Trim('"'),"utf-8",StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose() { }
}
