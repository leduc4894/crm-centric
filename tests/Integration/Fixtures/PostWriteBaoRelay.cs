using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Integration.Fixtures;

// Test-only TLS reverse proxy: delay delivery only after a real successful KV write.
public sealed class PostWriteBaoRelay : IAsyncDisposable
{
    private readonly TaskCompletionSource written = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WebApplication app;
    private readonly HttpClient upstream;
    private readonly X509Certificate2 certificate;
    private int directRequests;
    private ReadPause? readPause;
    public Uri Address { get; }
    public string AuthorityPem => certificate.ExportCertificatePem();
    public Task Written => written.Task;
    public int DirectRequests => Volatile.Read(ref directRequests);
    public void Release() => release.TrySetResult();
    public sealed class ReadPause
    {
        internal readonly TaskCompletionSource StartedSource=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseSource=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Started => StartedSource.Task;
        public void Release() => ReleaseSource.TrySetResult();
    }
    public ReadPause PauseNextRead()
    {
        var pause=new ReadPause();
        if (Interlocked.CompareExchange(ref readPause,pause,null) is not null) throw new InvalidOperationException("A read pause is already active.");
        return pause;
    }

    private PostWriteBaoRelay(WebApplication app, HttpClient upstream, X509Certificate2 certificate, Uri address)
    { this.app=app; this.upstream=upstream; this.certificate=certificate; Address=address; }

    public static async Task<PostWriteBaoRelay> StartAsync(OpenBaoFixture bao)
    {
        using var key=RSA.Create(2048);
        var request=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|X509KeyUsageFlags.KeyCertSign,true));
        var names=new SubjectAlternativeNameBuilder(); names.AddIpAddress(IPAddress.Loopback); names.AddDnsName("localhost"); request.CertificateExtensions.Add(names.Build());
        var cert=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        var upstream=bao.CreateClient(); upstream.BaseAddress=bao.Address;
        var builder=WebApplication.CreateSlimBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options=>options.Listen(IPAddress.Loopback,0,listener=>listener.UseHttps(cert)));
        var app=builder.Build();
        PostWriteBaoRelay? relay=null;
        app.Run(async context=>
        {
            if (context.Request.Path.StartsWithSegments("/v1/secret/data/direct")) Interlocked.Increment(ref relay!.directRequests);
            using var requestMessage=new HttpRequestMessage(new HttpMethod(context.Request.Method),context.Request.Path.Value!.TrimStart('/')+context.Request.QueryString);
            if (context.Request.Headers.TryGetValue("X-Vault-Token",out var token)) requestMessage.Headers.TryAddWithoutValidation("X-Vault-Token",token.ToArray());
            if (context.Request.ContentLength.GetValueOrDefault()>0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
            {
                requestMessage.Content=new StreamContent(context.Request.Body);
                if (context.Request.ContentType is { } contentType) requestMessage.Content.Headers.ContentType=MediaTypeHeaderValue.Parse(contentType);
            }
            using var response=await upstream.SendAsync(requestMessage,context.RequestAborted);
            var content=await response.Content.ReadAsByteArrayAsync(context.RequestAborted);
            if (context.Request.Method=="GET" && context.Request.Path.StartsWithSegments("/v1/secret/data/direct") && Interlocked.Exchange(ref relay!.readPause,null) is { } pause)
            {
                pause.StartedSource.TrySetResult();
                await pause.ReleaseSource.Task.WaitAsync(context.RequestAborted);
            }
            if (context.Request.Method=="POST" && context.Request.Path.StartsWithSegments("/v1/secret/data/direct") && response.IsSuccessStatusCode)
            {
                relay!.written.TrySetResult();
                await relay.release.Task.WaitAsync(context.RequestAborted);
            }
            context.Response.StatusCode=(int)response.StatusCode;
            if (response.Content.Headers.ContentType is { } type) context.Response.ContentType=type.ToString();
            await context.Response.Body.WriteAsync(content,context.RequestAborted);
            CryptographicOperations.ZeroMemory(content);
        });
        await app.StartAsync();
        var address=new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()+"/");
        relay=new(app,upstream,cert,address);
        return relay;
    }

    public async ValueTask DisposeAsync()
    {
        Release(); await app.StopAsync(); await app.DisposeAsync(); upstream.Dispose(); certificate.Dispose();
    }
}
