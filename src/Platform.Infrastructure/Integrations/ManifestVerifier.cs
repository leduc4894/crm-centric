using System.Security.Cryptography;
using System.Text.Json;
using NSec.Cryptography;

namespace Platform.Infrastructure.Integrations;

public sealed record PublisherTrust(string ModuleId, string KeyId, Uri Origin, PublicKey Key);

internal sealed record ManifestProof(string ModuleId, string KeyId, string KeyFingerprint, Uri Source, byte[] Sidecar);

public sealed class ManifestVerifier(IEnumerable<PublisherTrust> publishers, IReadOnlyDictionary<string,string>? eventNamespaces = null)
{
    private readonly PublisherTrust[] trust = publishers.ToArray();

    private readonly Dictionary<string,string> namespaces = new(eventNamespaces ?? new Dictionary<string,string>(), StringComparer.Ordinal);

    internal async Task<(byte[] Bytes, ManifestProof Proof, IReadOnlyList<PinnedSchema> Schemas)> FetchVerifiedAsync(Uri source, EndpointPolicy policy, CancellationToken cancellation)
    {
        if (!source.IsAbsoluteUri || source.Query.Length != 0 || source.Fragment.Length != 0)
            throw new HttpRequestException("MANIFEST_URL_INVALID");
        policy.RequireOrigin(source, trust.Select(p => p.Origin).ToArray());
        var sourceOrigin = new[] { source };
        var manifest = await policy.FetchDiscoveryAsync(source, sourceOrigin, 256 * 1024, cancellation);
        var sidecar = await policy.FetchDiscoveryAsync(new Uri(source.AbsoluteUri + ".sig.json"), sourceOrigin, 4096, cancellation);
        var proof = Authenticate(manifest, sidecar, source) ?? throw new InvalidDataException("MANIFEST_SIGNATURE_INVALID");
        namespaces.TryGetValue(proof.ModuleId, out var eventNamespace);
        if (eventNamespace is not null && namespaces.Any(p => p.Key != proof.ModuleId &&
            (p.Value == eventNamespace || p.Value.StartsWith(eventNamespace + ".", StringComparison.Ordinal) ||
             eventNamespace.StartsWith(p.Value + ".", StringComparison.Ordinal))))
            throw new InvalidDataException("MANIFEST_NAMESPACE_INVALID");
        var schemas = await ManifestSchemas.ReadAsync(manifest, source, eventNamespace,
            (uri, token) => policy.FetchDiscoveryAsync(uri, sourceOrigin, 65536, token), cancellation);
        return (manifest, proof, schemas);
    }

    // Only authenticates the exact fetched bytes. Descriptor validation precedes persistence.
    public string? Verify(ReadOnlyMemory<byte> manifest, ReadOnlyMemory<byte> sidecar, Uri source) =>
        Authenticate(manifest, sidecar, source) is null ? null : Convert.ToHexStringLower(SHA256.HashData(manifest.Span));

    internal ManifestProof? Authenticate(ReadOnlyMemory<byte> manifest, ReadOnlyMemory<byte> sidecar, Uri source)
    {
        if (manifest.Length is 0 or > 262144 || sidecar.Length is 0 or > 4096 ||
            !source.IsAbsoluteUri || source.Scheme != Uri.UriSchemeHttps ||
            source.UserInfo.Length + source.Fragment.Length + source.Query.Length != 0)
            return null;
        try
        {
            using var descriptor = JsonDocument.Parse(manifest);
            using var envelope = JsonDocument.Parse(sidecar);
            var root = envelope.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 3 ||
                !StringField(root, "algorithm", out var algorithm) || algorithm != "Ed25519" ||
                !StringField(root, "keyId", out var keyId) || keyId.Length is 0 or > 64 ||
                !keyId.All(Base64UrlCharacter) ||
                !StringField(root, "signature", out var encoded) || encoded.Length != 86 ||
                !encoded.All(Base64UrlCharacter) || !StringField(descriptor.RootElement, "moduleId", out var moduleId))
                return null;
            var signature = Convert.FromBase64String(encoded.Replace('-', '+').Replace('_', '/') + "==");
            if (Convert.ToBase64String(signature).TrimEnd('=').Replace('+', '-').Replace('/', '_') != encoded)
                return null;
            var matches = trust.Where(p => p.ModuleId == moduleId && p.KeyId == keyId &&
                EndpointPolicy.CanonicalOrigin(p.Origin) == EndpointPolicy.CanonicalOrigin(source)).Take(2).ToArray();
            return matches.Length == 1 && SignatureAlgorithm.Ed25519.Verify(matches[0].Key, manifest.Span, signature)
                ? new(moduleId, keyId, Convert.ToHexStringLower(SHA256.HashData(matches[0].Key.Export(KeyBlobFormat.RawPublicKey))),
                    source, sidecar.ToArray()) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Base64UrlCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';

    private static bool StringField(JsonElement obj, string name, out string value)
    {
        value = "";
        try
        {
            if (obj.ValueKind != JsonValueKind.Object || obj.EnumerateObject().Count(p => p.NameEquals(name)) != 1 ||
                !obj.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
                return false;
            value = property.GetString()!;
            return true;
        }
        catch (InvalidOperationException)
        {
            // JsonDocument defers Unicode decoding until a property name or string is read.
            return false;
        }
    }
}
