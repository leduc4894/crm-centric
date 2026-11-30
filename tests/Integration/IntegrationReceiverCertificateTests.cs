using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class IntegrationReceiverCertificateTests
{
    [Fact]
    public void Production_chain_rejects_missing_current_revocation_evidence()
    {
        using var rootKey=RSA.Create(2048); using var clientKey=RSA.Create(2048);
        using var root=Authority(rootKey); using var client=Client(root,clientKey,true);
        Assert.Null(IntegrationReceiverCertificateVerifier.VerifyChain(client,[root],DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Actual_tls_handshake_requires_a_client_certificate_from_the_trusted_authority()
    {
        using var rootKey=RSA.Create(2048); using var otherRootKey=RSA.Create(2048);
        using var clientKey=RSA.Create(2048); using var untrustedKey=RSA.Create(2048); using var serverKey=RSA.Create(2048);
        using var root=Authority(rootKey); using var otherRoot=Authority(otherRootKey);
        using var client=Client(root,clientKey,true); using var untrusted=Client(otherRoot,untrustedKey,true); using var serverCertificate=Client(root,serverKey,false);
        var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback,0,endpoint => endpoint.UseHttps(https => {
            https.ServerCertificate=serverCertificate;
            https.ClientCertificateMode=ClientCertificateMode.RequireCertificate;
            https.ClientCertificateValidation=(certificate,_,_) => IntegrationReceiverCertificateVerifier.VerifyFixtureChain(certificate,[root],DateTimeOffset.UtcNow) is not null;
        })));
        await using var server=builder.Build();
        server.Run(http => { http.Response.StatusCode=204; return Task.CompletedTask; });
        await server.StartAsync();
        var target=server.Urls.Single();
        HttpClient CreateClient(X509Certificate2? certificate)
        {
            var handler=new HttpClientHandler { ServerCertificateCustomValidationCallback=(_,cert,_,_) => cert is not null && cert.GetCertHashString(HashAlgorithmName.SHA256)==serverCertificate.GetCertHashString(HashAlgorithmName.SHA256) };
            if (certificate is not null) handler.ClientCertificates.Add(certificate);
            return new HttpClient(handler) { Timeout=TimeSpan.FromSeconds(5) };
        }
        using var valid=CreateClient(client); using var invalid=CreateClient(untrusted); using var missing=CreateClient(null);
        Assert.Equal(HttpStatusCode.NoContent,(await valid.GetAsync(target)).StatusCode);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => invalid.GetAsync(target));
        missing.DefaultRequestHeaders.Add("X-Forwarded-Client-Cert","forged");
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => missing.GetAsync(target));
    }
    internal static X509Certificate2 Authority(RSA key)
    {
        var request=new CertificateRequest("CN=fixture-root",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign|X509KeyUsageFlags.CrlSign,true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1),DateTimeOffset.UtcNow.AddDays(2));
    }
    internal static X509Certificate2 Client(X509Certificate2 root,RSA key,bool clientAuth)
    {
        var request=new CertificateRequest("CN=receiver",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,true));
        var eku=new OidCollection { new Oid(clientAuth ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1") };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku,true));
        using var certificate=request.Create(root,DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1),RandomNumberGenerator.GetBytes(16));
        return certificate.CopyWithPrivateKey(key);
    }
    [Fact]
    public void Chain_evidence_requires_trusted_root_client_eku_and_current_validity()
    {
        using var rootKey=RSA.Create(2048); using var otherKey=RSA.Create(2048); using var clientKey=RSA.Create(2048); using var badKey=RSA.Create(2048);
        using var root=Authority(rootKey); using var other=Authority(otherKey); using var client=Client(root,clientKey,true); using var serverOnly=Client(root,badKey,false);
        var evidence=IntegrationReceiverCertificateVerifier.VerifyFixtureChain(client,[root],DateTimeOffset.UtcNow); Assert.NotNull(evidence);
        Assert.DoesNotContain(client.Subject,evidence.ToString());
        Assert.Null(IntegrationReceiverCertificateVerifier.VerifyFixtureChain(client,[other],DateTimeOffset.UtcNow));
        Assert.Null(IntegrationReceiverCertificateVerifier.VerifyFixtureChain(serverOnly,[root],DateTimeOffset.UtcNow));
        Assert.Null(IntegrationReceiverCertificateVerifier.VerifyFixtureChain(client,[root],DateTimeOffset.UtcNow.AddDays(3)));
    }
    [Fact]
    public void Current_mapping_requires_exact_active_receiver_certificate_and_token_identity()
    {
        using var rootKey=RSA.Create(2048); using var clientKey=RSA.Create(2048); using var otherKey=RSA.Create(2048);
        using var root=Authority(rootKey); using var client=Client(root,clientKey,true); using var other=Client(root,otherKey,true);
        var evidence=IntegrationReceiverCertificateVerifier.VerifyFixtureChain(client,[root],DateTimeOffset.UtcNow)!;
        var otherEvidence=IntegrationReceiverCertificateVerifier.VerifyFixtureChain(other,[root],DateTimeOffset.UtcNow)!;
        var receiver=Guid.NewGuid(); var tenant=Guid.NewGuid(); var installation=Guid.NewGuid(); var generation=Guid.NewGuid();
        byte[] Snapshot(string receiverStatus,string bindingStatus) => JsonSerializer.SerializeToUtf8Bytes(new {
            receivers=new[] { new { id=receiver,certificateSha256=Convert.ToHexStringLower(client.GetCertHash(HashAlgorithmName.SHA256)),status=receiverStatus } },
            bindings=new[] { new { issuer="https://issuer.example/",clientId="client",audience="aud",receiverId=receiver,tenantId=tenant,installationId=installation,generationId=generation,scopes=new[] { "demo.read" },status=bindingStatus } } });
        var active=new VersionedIntegrationReceiverTrust(1,IntegrationReceiverTrustParser.Parse(Snapshot("active","active")));
        var resolved=IntegrationReceiverMapping.Resolve(active,evidence,"https://issuer.example/","client","aud");
        Assert.NotNull(resolved); Assert.Equal(receiver,resolved.ReceiverId); Assert.Equal(tenant,resolved.TenantId); Assert.Equal(installation,resolved.InstallationId); Assert.Equal(generation,resolved.GenerationId);
        Assert.Equal(evidence.ExpiresAt,resolved.CertificateExpiresAt);
        Assert.Null(IntegrationReceiverMapping.Resolve(active,evidence with { ExpiresAt=DateTimeOffset.UtcNow.AddSeconds(-1) },"https://issuer.example/","client","aud"));
        Assert.Null(IntegrationReceiverMapping.Resolve(active,otherEvidence,"https://issuer.example/","client","aud"));
        Assert.Null(IntegrationReceiverMapping.Resolve(active,evidence,"https://issuer.example/","other","aud"));
        Assert.Null(IntegrationReceiverMapping.Resolve(new(2,IntegrationReceiverTrustParser.Parse(Snapshot("revoked","active"))),evidence,"https://issuer.example/","client","aud"));
        Assert.Null(IntegrationReceiverMapping.Resolve(new(2,IntegrationReceiverTrustParser.Parse(Snapshot("active","revoked"))),evidence,"https://issuer.example/","client","aud"));
    }
}
