using Integration.Fixtures;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using NSec.Cryptography;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class InstallationSecurityTests
{
    [Theory]
    [InlineData("")]
    [InlineData("https://module.example 10.0.0.0/7")]
    [InlineData("https://module.example/path 10.42.0.0/16")]
    [InlineData("https://module.example 10.42.5.7/16")]
    [InlineData("https://module.example 127.0.0.0/8")]
    [InlineData("https://module.example 169.254.0.0/16")]
    [InlineData("https://module.example fd00::/8")]
    [InlineData("https://module.example 10.42.0.0/16;")]
    public void Invalid_private_route_rejects_the_worker_configuration(string setting) =>
        Assert.Throws<ArgumentException>(() => EndpointPolicy.ForInstallationWorker(setting));

    [Theory]
    [InlineData("other.example", 443, "10.42.0.1")]
    [InlineData("module.example", 444, "10.42.0.1")]
    [InlineData("module.example", 443, "10.43.0.1")]
    [InlineData("module.example", 443, "127.0.0.1")]
    [InlineData("module.example", 443, "169.254.169.254")]
    [InlineData("module.example", 443, "168.63.129.16")]
    [InlineData("module.example", 443, "fd00:ec2::254")]
    [InlineData("module.example", 443, "::ffff:10.42.0.1")]
    public async Task Private_route_rechecks_every_answer_before_dial(string host, int port, string secondAnswer)
    {
        var dials = 0;
        var policy = new EndpointPolicy((_, _) => Task.FromResult(new[] { IPAddress.Parse("10.42.0.1"), IPAddress.Parse(secondAnswer) }),
            (_, _) => { dials++; return ValueTask.FromResult<Stream>(new MemoryStream()); },
            privateNetworks: "https://module.example 10.42.0.0/16");
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => policy.ConnectAsync(new(host, port), default).AsTask());
        Assert.Equal("ENDPOINT_ADDRESS_DENIED", error.Message);
        Assert.Equal(0, dials);
    }

    [Fact]
    public void Unicode_and_ascii_idna_spellings_share_the_enrolled_https_origin()
    {
        new EndpointPolicy().RequireOrigin(new Uri("https://bücher.example:443/manifest"),
            [new Uri("https://xn--bcher-kva.example")]);
    }

    [Fact]
    public void ProductionTransportUsesOfflineSystemTrust()
    {
        using var handler = new EndpointPolicy().CreateHandler();
        var chain = Assert.IsType<System.Security.Cryptography.X509Certificates.X509ChainPolicy>(
            handler.SslOptions.CertificateChainPolicy);
        Assert.True(chain.DisableCertificateDownloads);
        Assert.Equal(System.Security.Cryptography.X509Certificates.X509ChainTrustMode.System, chain.TrustMode);
        Assert.Equal(System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck, chain.RevocationMode);
    }

    [Fact]
    public async Task SystemTrustRejectsFixtureAuthorityDuringTlsHandshake()
    {
        await using var fixture = new ManifestHttpsFixture(_ => Task.CompletedTask);
        await fixture.StartAsync();
        var source = ManifestHttpsFixture.Source;
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            fixture.Policy(useSystemTrust: true).FetchAsync(source, [source], 4096, default));
        Assert.Equal(1, fixture.Dials);
        Assert.Equal(0, fixture.Requests);
    }

    [Fact]
    public async Task TransportVerifiesHostnameAndResolvesEveryRedirect()
    {
        await using var fixture = new ManifestHttpsFixture(ctx =>
        {
            ctx.Response.Redirect("/next");
            return Task.CompletedTask;
        });
        await fixture.StartAsync();
        var wrongHost = new Uri("https://other.example.net/manifest");
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Policy().FetchAsync(wrongHost, [wrongHost], 4096, default));
        Assert.Equal(0, fixture.Requests);
        int lookups = 0;
        var policy = fixture.Policy(_ => [++lookups == 1 ? IPAddress.Parse("8.8.8.8") : IPAddress.Loopback]);
        var origin = ManifestHttpsFixture.Source;
        await Assert.ThrowsAsync<HttpRequestException>(() => policy.FetchAsync(origin, [origin], 4096, default));
        Assert.Equal(2, lookups);
        Assert.Equal(2, fixture.Dials);
        Assert.Equal(1, fixture.Requests);
    }

    [Fact]
    public async Task PublisherDiscoveryRejectsSameOriginRedirectBeforeSecondDial()
    {
        await using var fixture = new ManifestHttpsFixture(ctx =>
        {
            ctx.Response.Redirect("/next");
            return Task.CompletedTask;
        });
        await fixture.StartAsync();
        var source = ManifestHttpsFixture.Source;
        using var key = Key.Create(SignatureAlgorithm.Ed25519);
        var verifier = new ManifestVerifier([new("demo.module", "key1", source, key.PublicKey)]);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            verifier.FetchVerifiedAsync(source, fixture.Policy(), default));
        Assert.Equal("INSTALLATION_REDIRECT_DENIED", error.Message);
        Assert.Equal(1, fixture.Dials);
    }

    [Fact]
    public async Task DnsRebindAndForbiddenRedirectNeverConnect()
    {
        var answers = new Queue<IPAddress[]>([[IPAddress.Parse("8.8.8.8")], [IPAddress.Loopback]]);
        var connected = new List<IPAddress>();
        var policy = new EndpointPolicy((_, _) => Task.FromResult(answers.Dequeue()), (endpoint, _) =>
        {
            connected.Add(endpoint.Address);
            return ValueTask.FromResult<Stream>(new MemoryStream());
        });
        var origin = new Uri("https://module.example/manifest");
        using var first = await policy.ConnectAsync(new("module.example", 443), default);
        await Assert.ThrowsAsync<HttpRequestException>(() => policy.ConnectAsync(new("module.example", 443), default).AsTask());
        var redirects = new RedirectHandler();
        using var http = new HttpClient(redirects);
        await Assert.ThrowsAsync<HttpRequestException>(() => policy.FetchAsync(origin, [origin], 4096, http, default));
        Assert.Equal(new[] { origin }, redirects.Requests);
        Assert.Equal([IPAddress.Parse("8.8.8.8")], connected);
    }

    [Fact]
    public void BadPublisherSignatureRejected()
    {
        var algorithm = SignatureAlgorithm.Ed25519;
        using var key = Key.Create(algorithm);
        byte[] manifest = """{"moduleId":"demo.module"}"""u8.ToArray();
        var signature = Convert.ToBase64String(algorithm.Sign(key, manifest)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var sidecar = JsonSerializer.SerializeToUtf8Bytes(new { algorithm = "Ed25519", keyId = "sample", signature });
        var origin = new Uri("https://module.example/manifest");
        var verifier = new ManifestVerifier([new("demo.module", "sample", origin, key.PublicKey)]);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(manifest)), verifier.Verify(manifest, sidecar, origin));
        Assert.Null(verifier.Verify((byte[])[..manifest, 32], sidecar, origin));
        Assert.Null(verifier.Verify(manifest, sidecar, new Uri("https://elsewhere.example/manifest")));
        Assert.Null(new ManifestVerifier([]).Verify(manifest, sidecar, origin));
    }

    private sealed class RedirectHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            Requests.Add(request.RequestUri!);
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://elsewhere.example/schema");
            return Task.FromResult(response);
        }
    }
}
