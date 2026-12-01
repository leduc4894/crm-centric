using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using NSec.Cryptography;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class InstallationSecurityTests
{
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
