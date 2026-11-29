using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Platform.Infrastructure.Integration;

[assembly: InternalsVisibleTo("Integration")]

namespace Platform.Api.Integration;

internal sealed record ConsentInput(string ManifestHash,string[] Origins);
internal sealed record ApprovalInput(string ManifestHash,string[] SchemaHashes,string[] Scopes,string[] Origins);

// Validates request shape only. Authorization, current trust, revision checks,
// transactional effects and the response remain the endpoint's responsibility.
internal static class InstallationDecisionInput
{
    internal static bool TryRevision(string? value,out long revision)
    {
        revision=0;
        return value is not null && Regex.IsMatch(value,"\\A\"v[1-9][0-9]*\"\\z",RegexOptions.CultureInvariant) &&
            long.TryParse(value.AsSpan(2,value.Length-3),NumberStyles.None,CultureInfo.InvariantCulture,out revision) && revision>0;
    }

    internal static bool TryConsent(string json,out ConsentInput? input)
    {
        input=null;
        try
        {
            using var document=JsonDocument.Parse(json,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
            var root=document.RootElement; Fields(root,"manifestHash","approvedOrigins");
            input=new(Hash(root.GetProperty("manifestHash")),Array(root.GetProperty("approvedOrigins"),Origin));
            return true;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException) { return false; }
    }

    internal static bool TryApproval(string json,out ApprovalInput? input)
    {
        input=null;
        try
        {
            using var document=JsonDocument.Parse(json,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
            var root=document.RootElement; Fields(root,"manifestHash","schemaHashes","grantedScopes","approvedOrigins");
            input=new(Hash(root.GetProperty("manifestHash")),Array(root.GetProperty("schemaHashes"),Hash),
                Array(root.GetProperty("grantedScopes"),Scope),Array(root.GetProperty("approvedOrigins"),Origin));
            return true;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException) { return false; }
    }

    private static void Fields(JsonElement root,params string[] names)
    {
        if (root.ValueKind!=JsonValueKind.Object || root.GetPropertyCount()!=names.Length ||
            root.EnumerateObject().Any(p => !names.Contains(p.Name,StringComparer.Ordinal))) throw new InvalidDataException();
    }
    private static string[] Array(JsonElement element,Func<JsonElement,string> parse)
    {
        if (element.ValueKind!=JsonValueKind.Array) throw new InvalidDataException();
        var values=element.EnumerateArray().Select(parse).ToArray();
        if (values.Distinct(StringComparer.Ordinal).Count()!=values.Length) throw new InvalidDataException();
        return values;
    }
    private static string Text(JsonElement value) => value.ValueKind==JsonValueKind.String && value.GetString() is { } text ? text : throw new InvalidDataException();
    private static string Hash(JsonElement value)
    {
        var text=Text(value);
        return Regex.IsMatch(text,"\\A[a-f0-9]{64}\\z",RegexOptions.CultureInvariant) ? text : throw new InvalidDataException();
    }
    private static string Scope(JsonElement value)
    {
        var text=Text(value);
        return Regex.IsMatch(text,"\\A[a-z][a-zA-Z0-9.-]{0,127}\\z",RegexOptions.CultureInvariant) ? text : throw new InvalidDataException();
    }
    private static string Origin(JsonElement value)
    {
        var text=Text(value);
        return ManifestUrlIdentity.TryCanonicalize(text,out var canonical) && canonical==text+"/" ? text : throw new InvalidDataException();
    }
}
