using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Platform.Infrastructure.Integration;

// Parsed snapshots are still not authority to fetch or activate; callers must hold
// the current head lock and enforce actor, consent and egress policy separately.
internal static class InstallationTrustSnapshotParser
{
    internal static PublisherTrustSnapshot Parse(long revision, ReadOnlyMemory<byte> bytes)
    {
        if (revision <= 0 || bytes.Length is < 1 or > 1048576) throw Invalid();
        try
        {
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth=16, AllowDuplicateProperties=false });
            var root = json.RootElement;
            Fields(root, "publishers", "namespaces");
            var publishers = Array(root, "publishers", 1024);
            var namespaces = Array(root, "namespaces", 1024);
            var entries = ImmutableArray.CreateBuilder<PublisherTrustEntry>();
            var identities = new HashSet<(string,string)>();
            foreach (var item in publishers.EnumerateArray())
            {
                Fields(item, "moduleId", "keyId", "publicKey", "status", "allowedOrigins");
                var module = Module(String(item, "moduleId", 128));
                var keyId = String(item, "keyId", 64);
                if (!Regex.IsMatch(keyId, "\\A[A-Za-z0-9_-]+\\z") || !identities.Add((module,keyId))) throw Invalid();
                var encoded = String(item, "publicKey", 44);
                var key = Convert.FromBase64String(encoded);
                if (key.Length != 32 || Convert.ToBase64String(key) != encoded) throw Invalid();
                var status = String(item, "status", 7) switch { "active" => PublisherKeyStatus.Active, "revoked" => PublisherKeyStatus.Revoked, _ => throw Invalid() };
                var origins = Array(item, "allowedOrigins", 64);
                if (origins.GetArrayLength() == 0) throw Invalid();
                var allowed = ImmutableArray.CreateBuilder<Uri>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var origin in origins.EnumerateArray())
                {
                    if (origin.ValueKind != JsonValueKind.String) throw Invalid();
                    var value = origin.GetString()!;
                    if (!ManifestUrlIdentity.TryCanonicalize(value, out var canonical) || canonical != value + "/" || !seen.Add(value)) throw Invalid();
                    allowed.Add(new Uri(canonical));
                }
                entries.Add(new(module,keyId,[.. key],allowed.ToImmutable(),status));
            }
            var assignments = new List<EventNamespaceAssignment>();
            foreach (var item in namespaces.EnumerateArray())
            {
                Fields(item, "moduleId", "prefix");
                assignments.Add(new(Module(String(item,"moduleId",128)), String(item,"prefix",128)));
            }
            return new PublisherTrustSnapshot(revision, entries.ToImmutable(), assignments);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ManifestValidationException or InvalidOperationException)
        { throw Invalid(); }
    }

    private static string Module(string value) => Regex.IsMatch(value, "\\A[a-z0-9]+(\\.[a-z0-9-]+)+\\z") ? value : throw Invalid();
    private static InvalidDataException Invalid() => new("INSTALL_TRUST_SNAPSHOT_INVALID");
    private static void Fields(JsonElement value, params string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object || value.GetPropertyCount() != fields.Length ||
            value.EnumerateObject().Any(p => !fields.Contains(p.Name, StringComparer.Ordinal))) throw Invalid();
    }
    private static string String(JsonElement value, string name, int max)
    {
        if (!value.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String || property.GetString() is not { } text || text.Length is 0 || text.Length > max) throw Invalid();
        return text;
    }
    private static JsonElement Array(JsonElement value, string name, int max)
    {
        if (!value.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Array || property.GetArrayLength() > max) throw Invalid();
        return property;
    }
}
