using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corvus.Text.Json.Validator;

namespace Platform.Infrastructure.Integrations;

// New events only: accepted duplicates must bypass current catalog/schema validation.
internal static class DirectEventPayloadValidator
{
    private static readonly JsonSchema.Options Offline = new(allowFileSystemAndHttpResolution: false);
    internal static bool Validate(byte[] body, string headerId, string source, string type, string emailPointer, byte[] dataSchema)
    {
        if (body is null || dataSchema is null || source is null || type is null || emailPointer is null) return false;
        try
        {
            if (!DirectEventEnvelope.TryParse(body,headerId,out var envelope) || envelope is null ||
                envelope.Source != source || envelope.Type != type || !DirectEventSchemaPolicy.IsValid(dataSchema,emailPointer)) return false;
            using var document=JsonDocument.Parse(body,new JsonDocumentOptions { MaxDepth=64, AllowDuplicateProperties=false });
            var data=document.RootElement.GetProperty("data");
            var email=ReadEmail(data,emailPointer);
            if(email is null || email.EnumerateRunes().Count() is < 1 or > 320) return false;
            // Corvus caches by base URI; content-derived addresses keep pinned schemas isolated.
            var schemaUri="https://contracts.invalid/direct-event/"+Convert.ToHexStringLower(SHA256.HashData(dataSchema))+".json";
            var schema=JsonSchema.FromText(Encoding.UTF8.GetString(dataSchema),schemaUri,Offline);
            return schema.Validate(Encoding.UTF8.GetBytes(data.GetRawText()));
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or ArgumentException or UriFormatException or FormatException)
        { return false; }
    }
    internal static string? ReadEmail(JsonElement data, string emailPointer)
    {
        var target=data;
        foreach(var part in emailPointer[1..].Split('/'))
        {
            var name=part.Replace("~1","/",StringComparison.Ordinal).Replace("~0","~",StringComparison.Ordinal);
            if(target.ValueKind==JsonValueKind.Object && target.TryGetProperty(name,out var property)) target=property;
            else if(target.ValueKind==JsonValueKind.Array && name.Length>0 && (name.Length==1 || name[0]!='0') &&
                name.All(char.IsAsciiDigit) && int.TryParse(name,NumberStyles.None,CultureInfo.InvariantCulture,out var index) && index<target.GetArrayLength()) target=target[index];
            else return null;
        }
        if(target.ValueKind!=JsonValueKind.String) return null;
        return target.GetString();
    }
}
