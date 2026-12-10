using System.Text.Json;
using Corvus.Text.Json.Validator;

namespace Platform.Infrastructure.Integrations;

public static class DirectEventSchemaPolicy
{
    private static readonly Lazy<JsonSchema> MetaSchema = new(() => JsonSchema.FromUri(
        "https://json-schema.org/draft/2020-12/schema", new JsonSchema.Options(allowFileSystemAndHttpResolution: false)));

    public static bool IsValid(byte[] bytes, string pointer)
    {
        if (bytes.Length is 0 or > 65536 || pointer.Length is 0 or > 1024 || !ValidPointer(pointer)) return false;
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            if (document.RootElement.ValueKind != JsonValueKind.Object || !MetaSchema.Value.Validate(bytes)) return false;
            var budget = 8192;
            return Walk(document.RootElement, document.RootElement, 0, new HashSet<string>(), ref budget);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or UriFormatException or ArgumentException)
        {
            return false;
        }
    }

    private static bool ValidPointer(string pointer)
    {
        if (pointer[0] != '/' || pointer.Any(c => char.IsControl(c))) return false;
        for (var i = 0; i < pointer.Length; i++)
            if (pointer[i] == '~' && (++i == pointer.Length || pointer[i] is not ('0' or '1'))) return false;
        return true;
    }

    private static bool Walk(JsonElement root, JsonElement value, int depth, HashSet<string> references, ref int budget)
    {
        if (depth > 8 || --budget < 0) return false;
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) if (!Walk(root, item, depth + 1, references, ref budget)) return false;
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (property.Name is "$id" or "$anchor" or "$dynamicAnchor" or "$dynamicRef" or "$recursiveRef" or "$recursiveAnchor") return false;
                // Regex execution has no bounded-time guarantee in the schema validator.
                if ((property.Name == "pattern" && property.Value.ValueKind == JsonValueKind.String) || property.Name == "patternProperties") return false;
                if (property.Name == "$schema" && (property.Value.ValueKind != JsonValueKind.String ||
                    property.Value.GetString() != "https://json-schema.org/draft/2020-12/schema")) return false;
                if (property.Name == "$ref")
                {
                    if (property.Value.ValueKind != JsonValueKind.String) return false;
                    var reference = property.Value.GetString()!;
                    if (!reference.StartsWith('#') || !references.Add(reference) || !Resolve(root, reference, out var target)) return false;
                    if (!Walk(root, target, depth + 1, references, ref budget)) return false;
                    references.Remove(reference);
                }
                else if (!Walk(root, property.Value, depth + 1, references, ref budget)) return false;
            }
        }
        return true;
    }

    private static bool Resolve(JsonElement root, string reference, out JsonElement target)
    {
        target = root;
        var pointer = Uri.UnescapeDataString(reference[1..]);
        if (pointer.Length == 0) return true;
        if (!ValidPointer(pointer)) return false;
        foreach (var part in pointer[1..].Split('/'))
        {
            var name = part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (target.ValueKind == JsonValueKind.Object && target.TryGetProperty(name, out var child)) target = child;
            else if (target.ValueKind == JsonValueKind.Array && name.Length > 0 && (name.Length == 1 || name[0] != '0') &&
                name.All(char.IsAsciiDigit) && int.TryParse(name, out var index) && index < target.GetArrayLength()) target = target[index];
            else return false;
        }
        return target.ValueKind is JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False;
    }
}
