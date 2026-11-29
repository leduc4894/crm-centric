using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Platform.Infrastructure.Integration;

namespace Platform.Api.Integration;

// Shape validation only. Authentication, JWT validation, live introspection,
// mapping, replay reservation and authorization are separate mandatory steps.
internal sealed record AuthorizationGateInput(Guid CheckId,Guid ActionRunId,string ActionId,Uri ActionEndpoint,string RequestHash,[property:JsonIgnore] string Token)
{
    public override string ToString() => nameof(AuthorizationGateInput);

    internal static bool TryParse(ReadOnlyMemory<byte> body,out AuthorizationGateInput? input)
    {
        input=null;
        if (body.Length is <1 or >32768) return false;
        try
        {
            using var document=JsonDocument.Parse(body,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=4 });
            var root=document.RootElement;
            string[] names=["checkId","actionRunId","actionId","actionEndpoint","requestHash","token"];
            if (root.ValueKind!=JsonValueKind.Object || root.GetPropertyCount()!=names.Length || root.EnumerateObject().Any(p => !names.Contains(p.Name,StringComparer.Ordinal))) return false;
            var check=Text(root,"checkId"); var run=Text(root,"actionRunId"); var action=Text(root,"actionId");
            var endpoint=Text(root,"actionEndpoint"); var hash=Text(root,"requestHash"); var token=Text(root,"token");
            if (!Guid.TryParseExact(check,"D",out var checkId) || checkId==Guid.Empty || check!=checkId.ToString("D") ||
                !Guid.TryParseExact(run,"D",out var actionRun) || actionRun==Guid.Empty || run!=actionRun.ToString("D") ||
                action.Length is <1 or >128 || !Regex.IsMatch(action,"\\A[a-z][a-zA-Z0-9.-]*\\.v[1-9][0-9]*\\z",RegexOptions.CultureInvariant) ||
                endpoint.Length is <1 or >2048 || !endpoint.StartsWith("https://",StringComparison.Ordinal) || endpoint.Contains('#') || endpoint.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c=='\\') ||
                !Uri.TryCreate(endpoint,new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization=true },out var uri) ||
                uri.Scheme!=Uri.UriSchemeHttps || uri.UserInfo.Length!=0 || uri.Fragment.Length!=0 ||
                hash.Length!=64 || hash.Any(c => c is not (>= 'a' and <= 'f' or >= '0' and <= '9')) ||
                token.Length is <1 or >16384) return false;
            var authorityEnd=endpoint.AsSpan("https://".Length).IndexOfAny('/', '?', '#');
            var origin=authorityEnd<0 ? endpoint : endpoint[..("https://".Length+authorityEnd)];
            if (!ManifestUrlIdentity.TryCanonicalize(origin,out _)) return false;
            input=new(checkId,actionRun,action,uri,hash,token); return true;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or ArgumentException or KeyNotFoundException)
        { return false; }
    }

    private static string Text(JsonElement root,string name)
    {
        var value=root.GetProperty(name);
        return value.ValueKind==JsonValueKind.String && value.GetString() is { } text ? text : throw new InvalidOperationException();
    }
}
