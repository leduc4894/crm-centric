using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Platform.Infrastructure.Integration;

// Chain validation alone is not proof of a TLS handshake or an operator trust fence.
internal sealed record IntegrationReceiverCertificateEvidence(string CertificateSha256, DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(IntegrationReceiverCertificateEvidence);
}

internal static class IntegrationReceiverCertificateVerifier
{
    internal static IntegrationReceiverCertificateEvidence? VerifyChain(
        X509Certificate2 certificate, IReadOnlyCollection<X509Certificate2> trustedRoots, DateTimeOffset now)
    {
        // Offline revocation can perform network retrieval on some platforms.
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return null;
        return Verify(certificate,trustedRoots,now,X509RevocationMode.Offline);
    }

    // Deliberately restricted to synthetic tests that have no CRL. Never use
    // this path as receiver authentication or production revocation evidence.
    internal static IntegrationReceiverCertificateEvidence? VerifyFixtureChain(
        X509Certificate2 certificate, IReadOnlyCollection<X509Certificate2> trustedRoots, DateTimeOffset now) =>
        Verify(certificate,trustedRoots,now,X509RevocationMode.NoCheck);

    private static IntegrationReceiverCertificateEvidence? Verify(
        X509Certificate2 certificate, IReadOnlyCollection<X509Certificate2> trustedRoots, DateTimeOffset now,X509RevocationMode revocation)
    {
        if (certificate is null || trustedRoots is null || trustedRoots.Count is < 1 or > 32)
            return null;
        try
        {
            var constraints = certificate.Extensions.OfType<X509BasicConstraintsExtension>().ToArray();
            var usages = certificate.Extensions.OfType<X509KeyUsageExtension>().ToArray();
            var eku = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().ToArray();
            if (constraints.Length != 1 || constraints[0].CertificateAuthority || usages.Length != 1 ||
                !usages[0].KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature) || eku.Length != 1 ||
                !eku[0].EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == "1.3.6.1.5.5.7.3.2"))
                return null;

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            foreach (var root in trustedRoots) chain.ChainPolicy.CustomTrustStore.Add(root);
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.RevocationMode = revocation;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            chain.ChainPolicy.VerificationTime = now.UtcDateTime;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.2"));
            if (!chain.Build(certificate)) return null;
            return new(Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256)),
                chain.ChainElements.Cast<X509ChainElement>().Select(element => new DateTimeOffset(element.Certificate.NotAfter.ToUniversalTime())).Min());
        }
        catch (CryptographicException) { return null; }
        catch (ArgumentException) { return null; }
    }
}

internal sealed record ResolvedIntegrationReceiver(long Revision, Guid ReceiverId, Guid TenantId,
    Guid InstallationId, Guid GenerationId, ImmutableArray<string> Scopes, DateTimeOffset CertificateExpiresAt)
{
    public override string ToString() => nameof(ResolvedIntegrationReceiver);
}

internal static class IntegrationReceiverMapping
{
    internal static ResolvedIntegrationReceiver? Resolve(VersionedIntegrationReceiverTrust trust,
        IntegrationReceiverCertificateEvidence evidence, string issuer, string clientId, string audience)
    {
        if (evidence.ExpiresAt <= DateTimeOffset.UtcNow) return null;
        var bindings = trust.Snapshot.Bindings.Where(b => b.Issuer == issuer && b.ClientId == clientId && b.Audience == audience).Take(2).ToArray();
        if (bindings.Length != 1 || !bindings[0].Active) return null;
        var binding = bindings[0];
        var receivers = trust.Snapshot.Receivers.Where(r => r.Id == binding.ReceiverId).Take(2).ToArray();
        if (receivers.Length != 1 || !receivers[0].Active || receivers[0].CertificateSha256 != evidence.CertificateSha256) return null;
        return new(trust.Revision, binding.ReceiverId, binding.TenantId, binding.InstallationId, binding.GenerationId, binding.Scopes, evidence.ExpiresAt);
    }
}
