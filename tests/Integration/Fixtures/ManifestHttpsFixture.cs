using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Platform.Infrastructure.Integrations;

namespace Integration.Fixtures;

internal sealed class ManifestHttpsFixture : IAsyncDisposable
{
    private readonly WebApplication server;
    private readonly X509Certificate2 authority, leaf;
    private IPEndPoint listener = null!;
    internal int Dials { get; private set; }
    internal int Requests { get; private set; }
    internal static Uri Source => new("https://demo.example.net/manifest");

    private readonly string hostname;

    internal ManifestHttpsFixture(Func<HttpContext,Task> respond, string hostname = "demo.example.net")
    {
        this.hostname = hostname;
        using var caKey = RSA.Create(2048);
        using var leafKey = RSA.Create(2048);
        var now = DateTimeOffset.UtcNow;
        var ca = new CertificateRequest("CN=Manifest Fixture Root " + hostname, caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        ca.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var signer = ca.CreateSelfSigned(now.AddMinutes(-2), now.AddHours(1));
        authority = X509CertificateLoader.LoadCertificate(signer.RawData);
        var request = new CertificateRequest("CN=" + hostname, leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(hostname);
        request.CertificateExtensions.Add(san.Build());
        using var signed = request.Create(signer, now.AddMinutes(-1), now.AddMinutes(30), RandomNumberGenerator.GetBytes(16));
        leaf = signed.CopyWithPrivateKey(leafKey);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, l => l.UseHttps(leaf)));
        server = builder.Build();
        server.Run(async ctx => { Requests++; await respond(ctx); });
    }

    internal async Task StartAsync()
    {
        await server.StartAsync();
        listener = new(IPAddress.Loopback, new Uri(server.Urls.Single()).Port);
    }

    internal EndpointPolicy Policy(Func<string,IPAddress[]>? resolve = null, bool useSystemTrust = false, bool privateOrigin = false, Func<CancellationToken, Task>? beforeDial = null) => new(
        (host, _) => Task.FromResult(resolve?.Invoke(host) ?? [IPAddress.Parse(privateOrigin ? "10.40.8.7" : "8.8.8.8")]),
        async (endpoint, token) =>
        {
            if (!endpoint.Address.Equals(IPAddress.Parse(privateOrigin ? "10.40.8.7" : "8.8.8.8"))) throw new InvalidOperationException("Unexpected dial");
            Dials++;
            if (beforeDial is not null) await beforeDial(token);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try { await socket.ConnectAsync(listener, token); return new NetworkStream(socket, ownsSocket: true); }
            catch { socket.Dispose(); throw; }
        }, useSystemTrust ? null : authority, privateOrigin ? "https://demo.example.net 10.40.8.0/24" : null);

    internal EndpointPolicy PolicyWith(ManifestHttpsFixture peer)
    {
        var local = IPAddress.Parse("8.8.8.8");
        var remote = IPAddress.Parse("1.1.1.1");
        return new EndpointPolicy((host, _) => Task.FromResult<IPAddress[]>(host == hostname ? [local] : host == peer.hostname ? [remote] : []),
            async (endpoint, ct) =>
            {
                var target = endpoint.Address.Equals(local) ? this : peer;
                var socket = new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
                try { await socket.ConnectAsync(target.listener,ct); return new NetworkStream(socket, ownsSocket:true); }
                catch { socket.Dispose(); throw; }
            }, authority, additionalAuthority:peer.authority);
    }

    public async ValueTask DisposeAsync()
    {
        await server.DisposeAsync();
        leaf.Dispose();
        authority.Dispose();
    }
}
