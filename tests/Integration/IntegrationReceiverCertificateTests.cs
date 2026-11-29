using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class IntegrationReceiverCertificateTests
{
    private static X509Certificate2 Authority(RSA key)
    {
        var request=new CertificateRequest("CN=fixture-root",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign|X509KeyUsageFlags.CrlSign,true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1),DateTimeOffset.UtcNow.AddDays(2));
    }
    private static X509Certificate2 Client(X509Certificate2 root,RSA key,bool clientAuth)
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
        var evidence=IntegrationReceiverCertificateVerifier.VerifyChain(client,[root],DateTimeOffset.UtcNow); Assert.NotNull(evidence);
        Assert.DoesNotContain(client.Subject,evidence.ToString());
        Assert.Null(IntegrationReceiverCertificateVerifier.VerifyChain(client,[other],DateTimeOffset.UtcNow));
        Assert.Null(IntegrationReceiverCertificateVerifier.VerifyChain(serverOnly,[root],DateTimeOffset.UtcNow));
        Assert.Null(IntegrationReceiverCertificateVerifier.VerifyChain(client,[root],DateTimeOffset.UtcNow.AddDays(3)));
    }
    [Fact]
    public void Current_mapping_requires_exact_active_receiver_certificate_and_token_identity()
    {
        using var rootKey=RSA.Create(2048); using var clientKey=RSA.Create(2048); using var otherKey=RSA.Create(2048);
        using var root=Authority(rootKey); using var client=Client(root,clientKey,true); using var other=Client(root,otherKey,true);
        var evidence=IntegrationReceiverCertificateVerifier.VerifyChain(client,[root],DateTimeOffset.UtcNow)!;
        var otherEvidence=IntegrationReceiverCertificateVerifier.VerifyChain(other,[root],DateTimeOffset.UtcNow)!;
        var receiver=Guid.NewGuid(); var tenant=Guid.NewGuid(); var installation=Guid.NewGuid(); var generation=Guid.NewGuid();
        byte[] Snapshot(string receiverStatus,string bindingStatus) => JsonSerializer.SerializeToUtf8Bytes(new {
            receivers=new[] { new { id=receiver,certificateSha256=Convert.ToHexStringLower(client.GetCertHash(HashAlgorithmName.SHA256)),status=receiverStatus } },
            bindings=new[] { new { issuer="https://issuer.example/",clientId="client",audience="aud",receiverId=receiver,tenantId=tenant,installationId=installation,generationId=generation,scopes=new[] { "demo.read" },status=bindingStatus } } });
        var active=new VersionedIntegrationReceiverTrust(1,IntegrationReceiverTrustParser.Parse(Snapshot("active","active")));
        var resolved=IntegrationReceiverMapping.Resolve(active,evidence,"https://issuer.example/","client","aud");
        Assert.NotNull(resolved); Assert.Equal(receiver,resolved.ReceiverId); Assert.Equal(tenant,resolved.TenantId); Assert.Equal(installation,resolved.InstallationId); Assert.Equal(generation,resolved.GenerationId);
        Assert.Null(IntegrationReceiverMapping.Resolve(active,otherEvidence,"https://issuer.example/","client","aud"));
        Assert.Null(IntegrationReceiverMapping.Resolve(active,evidence,"https://issuer.example/","other","aud"));
        Assert.Null(IntegrationReceiverMapping.Resolve(new(2,IntegrationReceiverTrustParser.Parse(Snapshot("revoked","active"))),evidence,"https://issuer.example/","client","aud"));
        Assert.Null(IntegrationReceiverMapping.Resolve(new(2,IntegrationReceiverTrustParser.Parse(Snapshot("active","revoked"))),evidence,"https://issuer.example/","client","aud"));
    }
}
