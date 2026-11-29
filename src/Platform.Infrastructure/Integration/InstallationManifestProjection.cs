using System.Collections.Immutable;
using System.Text.Json;

namespace Platform.Infrastructure.Integration;

// Derivation only; verification, trust, consent and persistence are separate guards.
internal sealed record InstallationManifestProjection(string ModuleId, string Version, string ManifestHash,
    ImmutableArray<string> RequestedScopes, ImmutableArray<string> RequestedOrigins, ImmutableArray<string> CrossOriginSchemaOrigins)
{
    internal static InstallationManifestProjection Create(ValidatedManifest manifest)
    {
        var all = new HashSet<string>(StringComparer.Ordinal);
        var schemaOrigins = new HashSet<string>(StringComparer.Ordinal);
        string baseOrigin = Origin(manifest.BaseUrl);
        // Inspect every signed spelling before SchemaReference.Uri equality can
        // collapse distinct raw authorities during validation.
        foreach (var kind in new[] { "events", "actions", "panels" })
            if (manifest.Document.TryGetProperty(kind, out var signedDescriptors))
                foreach (var descriptor in signedDescriptors.EnumerateArray())
                    foreach (var field in new[] { "schema", "inputSchema", "outputSchema" })
                        if (descriptor.TryGetProperty(field, out var schema))
                            _ = Origin(new Uri(schema.GetProperty("uri").GetString()!, UriKind.Absolute));
        foreach (var schema in manifest.SchemaReferences)
        {
            var origin = Origin(schema.Uri);
            all.Add(origin);
            if (origin != baseOrigin) schemaOrigins.Add(origin);
        }
        void Add(JsonElement value, string field)
        {
            if (value.TryGetProperty(field, out var target)) all.Add(Origin(new Uri(target.GetString()!, UriKind.Absolute)));
        }
        Add(manifest.Document, "navigationUrl");
        Add(manifest.Document, "healthUrl");
        foreach (var kind in new[] { "actions", "panels" })
            if (manifest.Document.TryGetProperty(kind, out var descriptors))
                foreach (var descriptor in descriptors.EnumerateArray()) Add(descriptor, "endpoint");
        var scopes = manifest.Document.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!).Order(StringComparer.Ordinal).ToImmutableArray();
        return new(manifest.Publisher.ModuleId, manifest.Version, manifest.Publisher.ManifestHash,
            scopes, all.Order(StringComparer.Ordinal).ToImmutableArray(), schemaOrigins.Order(StringComparer.Ordinal).ToImmutableArray());
    }

    internal static string Origin(Uri uri)
    {
        FetchPolicy.Origin(uri);
        var raw = uri.OriginalString;
        var schemeEnd = raw.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) throw new ManifestFetchException(FetchFailure.InvalidTarget);
        var authorityStart = schemeEnd + 3;
        var relativeEnd = raw.AsSpan(authorityStart).IndexOfAny('/', '?', '#');
        var rawOrigin = relativeEnd < 0 ? raw : raw[..(authorityStart + relativeEnd)];
        if (!ManifestUrlIdentity.TryCanonicalize(rawOrigin, out var canonical)) throw new ManifestFetchException(FetchFailure.InvalidTarget);
        return canonical[..^1];
    }
}
