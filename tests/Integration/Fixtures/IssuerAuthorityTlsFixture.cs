using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Integration.Fixtures;

internal sealed class IssuerAuthorityTlsFixture : IAsyncDisposable
{
    private readonly WebApplication crlHost;
    private readonly X509Certificate2 server;
    internal X509Certificate2 Root { get; }
    internal X509Certificate2 Client { get; }
    internal X509Certificate2 Other { get; }
    internal X509Certificate2 Revoked { get; }
    internal byte[] ServerFingerprint => server.GetCertHash(HashAlgorithmName.SHA256);
    private IssuerAuthorityTlsFixture(WebApplication host,X509Certificate2 root,X509Certificate2 client,X509Certificate2 other,
        X509Certificate2 revoked,X509Certificate2 server)
    { crlHost=host; Root=root; Client=client; Other=other; Revoked=revoked; this.server=server; }

    internal static async Task<IssuerAuthorityTlsFixture> StartAsync()
    {
        var builder=WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(host => host.Listen(IPAddress.Loopback,0));
        var host=builder.Build();
        byte[] crl=[];
        host.MapGet("/issuer.crl",() => Results.Bytes(crl,"application/pkix-crl"));
        await host.StartAsync();
        using var rootKey=RSA.Create(2048);
        var rootRequest=new CertificateRequest("CN=issuer-fixture-"+Guid.NewGuid().ToString("N"),rootKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign|X509KeyUsageFlags.CrlSign,true));
        rootRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rootRequest.PublicKey,false));
        var root=rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(1));
        X509Certificate2 Leaf(string name,bool isServer)
        {
            using var key=RSA.Create(2048);
            var request=new CertificateRequest("CN="+name,key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection {
                new Oid(isServer ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") },true));
            if (isServer)
            {
                var names=new SubjectAlternativeNameBuilder();
                names.AddDnsName(name);
                request.CertificateExtensions.Add(names.Build());
            }
            request.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([host.Urls.Single()+"/issuer.crl"]));
            using var certificate=request.Create(root,DateTimeOffset.UtcNow.AddMinutes(-2),DateTimeOffset.UtcNow.AddHours(1),RandomNumberGenerator.GetBytes(16));
            return certificate.CopyWithPrivateKey(key);
        }
        var client=Leaf("issuer-worker",false);
        var other=Leaf("other-worker",false);
        var revoked=Leaf("revoked-worker",false);
        var server=Leaf("authority.fixture.test",true);
        var list=new CertificateRevocationListBuilder();
        list.AddEntry(revoked);
        crl=list.Build(root,1,DateTimeOffset.UtcNow.AddHours(1),HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1,DateTimeOffset.UtcNow.AddMinutes(-1));
        return new(host,root,client,other,revoked,server);
    }

    private X509ChainPolicy Trust(X509RevocationMode mode)
    {
        var policy=new X509ChainPolicy { TrustMode=X509ChainTrustMode.CustomRootTrust,RevocationMode=mode,
            RevocationFlag=X509RevocationFlag.ExcludeRoot,DisableCertificateDownloads=mode==X509RevocationMode.Offline,
            UrlRetrievalTimeout=TimeSpan.FromSeconds(3) };
        policy.CustomTrustStore.Add(Root);
        return policy;
    }

    internal void PrimeCurrentCrl()
    {
        // Only the fixture primes the OS CRL cache from its local distribution point.
        // The production verifier and both handshake peers validate offline.
        using var chain=new X509Chain { ChainPolicy=Trust(X509RevocationMode.Online) };
        if (!chain.Build(Client)) throw new InvalidOperationException("FIXTURE_CURRENT_CRL_UNAVAILABLE");
    }

    internal async Task<T> ExchangeAsync<T>(X509Certificate2 caller,byte[] expectedServer,
        Func<SslStream,CancellationToken,Task<T>> read)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        async Task<T> Serve()
        {
            using var socket=await listener.AcceptTcpClientAsync(timeout.Token);
            using var ssl=new SslStream(socket.GetStream());
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
                ServerCertificate=server,ClientCertificateRequired=true,EnabledSslProtocols=SslProtocols.Tls13,
                CertificateChainPolicy=Trust(X509RevocationMode.Offline),AllowTlsResume=false
            },timeout.Token);
            return await read(ssl,timeout.Token);
        }
        async Task Connect()
        {
            using var socket=new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port,timeout.Token);
            using var ssl=new SslStream(socket.GetStream(),false,(_,certificate,_,errors) =>
                errors==SslPolicyErrors.None && certificate is not null &&
                CryptographicOperations.FixedTimeEquals(expectedServer,certificate.GetCertHash(HashAlgorithmName.SHA256)));
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                TargetHost="authority.fixture.test",ClientCertificates=new X509CertificateCollection { caller },
                CertificateChainPolicy=Trust(X509RevocationMode.Offline),EnabledSslProtocols=SslProtocols.Tls13,AllowTlsResume=false
            },timeout.Token);
        }
        var serving=Serve();
        await Task.WhenAll(Connect(),serving);
        return await serving;
    }

    public async ValueTask DisposeAsync()
    {
        await crlHost.DisposeAsync();
        server.Dispose(); Revoked.Dispose(); Other.Dispose(); Client.Dispose(); Root.Dispose();
    }
}
