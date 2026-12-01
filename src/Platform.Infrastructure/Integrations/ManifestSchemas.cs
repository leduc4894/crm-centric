using System.Security.Cryptography;
using System.Text.Json;
using Corvus.Text.Json.Validator;

namespace Platform.Infrastructure.Integrations;

internal sealed record PinnedSchema(Uri Uri, string Version, string Sha256, byte[] Bytes);

internal static class ManifestSchemas
{
    private static readonly JsonSchema.Options Offline = new(allowFileSystemAndHttpResolution: false);
    private static readonly Lazy<JsonSchema> SchemaContract = new(() =>
        JsonSchema.FromUri("https://json-schema.org/draft/2020-12/schema", Offline));
    private static readonly Lazy<JsonSchema> ManifestContract = new(() =>
    {
        using var stream = typeof(ManifestSchemas).Assembly.GetManifestResourceStream("module-manifest.schema.json")!;
        using var reader = new StreamReader(stream);
        return JsonSchema.FromText(reader.ReadToEnd(), "https://contracts.invalid/module-manifest.schema.json", Offline);
    });

    internal static async Task<IReadOnlyList<PinnedSchema>> ReadAsync(byte[] manifest, Uri source,
        Func<Uri, CancellationToken, Task<byte[]>> fetch, CancellationToken cancellation)
    {
        using var document = JsonDocument.Parse(manifest, new() { AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (!ManifestContract.Value.Validate(manifest))
            throw new InvalidDataException("MANIFEST_SHAPE_INVALID");
        var origin = Origin(root.GetProperty("baseUrl"), source);
        foreach (var field in new[] { "navigationUrl", "healthUrl" })
            if (root.TryGetProperty(field, out var link)) Origin(link, origin);
        var scopes = root.GetProperty("permissions").EnumerateArray().Select(s => s.GetString()!).ToHashSet(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var schemas = new Dictionary<(Uri Uri, string Version), PinnedSchema>();
        foreach (var group in new[] { "events", "actions", "panels" })
        {
            if (!root.TryGetProperty(group, out var descriptors)) continue;
            foreach (var descriptor in descriptors.EnumerateArray())
            {
                if (!ids.Add(descriptor.GetProperty(group == "events" ? "type" : "id").GetString()!))
                    throw new InvalidDataException("MANIFEST_DESCRIPTOR_DUPLICATE");
                if (descriptor.GetProperty("requiredScopes").EnumerateArray().Any(s => !scopes.Contains(s.GetString()!)))
                    throw new InvalidDataException("MANIFEST_SCOPE_INVALID");
                if (descriptor.TryGetProperty("endpoint", out var endpoint)) Origin(endpoint, origin);
                foreach (var field in new[] { "schema", "inputSchema", "outputSchema" })
                {
                    if (!descriptor.TryGetProperty(field, out var reference)) continue;
                    var uri = Origin(reference.GetProperty("uri"), origin);
                    var version = reference.GetProperty("version").GetString()!;
                    var hash = reference.GetProperty("sha256").GetString()!;
                    if (!schemas.TryGetValue((uri, version), out var pin))
                    {
                        var bytes = await fetch(uri, cancellation);
                        if (bytes.Length is 0 or > 65536 || Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash)
                            throw new InvalidDataException("SCHEMA_HASH_INVALID");
                        pin = new(uri, version, hash, bytes);
                        schemas.Add((uri, version), pin);
                    }
                    if (hash != pin.Sha256) throw new InvalidDataException("SCHEMA_HASH_INVALID");
                    CheckSchema(pin.Bytes, group == "panels");
                }
            }
        }
        return schemas.Values.ToArray();
    }

    private static Uri Origin(JsonElement value, Uri origin)
    {
        if (!Uri.TryCreate(value.GetString(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority))
            throw new InvalidDataException("ENDPOINT_ORIGIN_DENIED");
        return uri;
    }

    private static void CheckSchema(byte[] bytes, bool panel)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 8, AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (!SchemaContract.Value.Validate(bytes)) throw new InvalidDataException("SCHEMA_INVALID");
            var budget = 8192;
            Walk(root, root, 0, panel, ref budget);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("SCHEMA_INVALID", ex);
        }
    }

    private static void Walk(JsonElement root, JsonElement schema, int depth, bool panel, ref int budget)
    {
        if (depth > 8 || --budget < 0) throw new InvalidDataException("SCHEMA_DEPTH_INVALID");
        if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False && !panel) return;
        if (schema.ValueKind != JsonValueKind.Object) throw new InvalidDataException("SCHEMA_INVALID");
        if (panel && !schema.TryGetProperty("type", out _) && !schema.TryGetProperty("$ref", out _))
            throw new InvalidDataException("PANEL_SCHEMA_UNSUPPORTED");
        foreach (var property in schema.EnumerateObject())
        {
            var name = property.Name;
            var value = property.Value;
            if (name is "$id" or "$anchor" or "$dynamicAnchor" or "$dynamicRef" or "$recursiveRef" or "$recursiveAnchor")
                throw new InvalidDataException("SCHEMA_REFERENCE_INVALID");
            if (name == "$schema" && value.GetString() != "https://json-schema.org/draft/2020-12/schema")
                throw new InvalidDataException("SCHEMA_DIALECT_INVALID");
            if (name == "$ref")
            {
                var pointer = value.GetString();
                if (pointer == null || !pointer.StartsWith("#/", StringComparison.Ordinal))
                    throw new InvalidDataException("SCHEMA_REFERENCE_INVALID");
                var target = root;
                foreach (var part in pointer[2..].Split('/'))
                    if (target.ValueKind != JsonValueKind.Object || !target.TryGetProperty(part.Replace("~1","/").Replace("~0","~"), out target))
                        throw new InvalidDataException("SCHEMA_REFERENCE_INVALID");
                Walk(root, target, depth + 1, panel, ref budget);
                continue;
            }
            if (panel && name is not ("$schema" or "$defs" or "title" or "description" or "type" or "additionalProperties"
                or "properties" or "required" or "format" or "minimum" or "maximum" or "minLength" or "maxLength"))
                throw new InvalidDataException("PANEL_SCHEMA_UNSUPPORTED");
            if (panel && name == "type")
            {
                var types = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [value];
                if (types.Any(t => t.GetString() is not ("object" or "string" or "null" or "number" or "integer" or "boolean")))
                    throw new InvalidDataException("PANEL_SCHEMA_UNSUPPORTED");
            }
            if (panel && name == "format" && value.GetString() is not ("date" or "date-time"))
                throw new InvalidDataException("PANEL_SCHEMA_UNSUPPORTED");
            if (name is "properties" or "patternProperties" or "$defs" or "dependentSchemas")
                foreach (var child in value.EnumerateObject()) Walk(root, child.Value, depth + 1, panel, ref budget);
            if (name is "allOf" or "oneOf" or "anyOf" or "prefixItems")
                foreach (var child in value.EnumerateArray()) Walk(root, child, depth + 1, panel, ref budget);
            if (name is "not" or "if" or "then" or "else" or "items" or "contains" or "propertyNames"
                or "unevaluatedItems" or "unevaluatedProperties" or "additionalProperties")
            {
                if (name == "additionalProperties" && value.ValueKind == JsonValueKind.False) continue;
                Walk(root, value, depth + 1, panel, ref budget);
            }
        }
    }
}
