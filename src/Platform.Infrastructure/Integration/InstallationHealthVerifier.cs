using System.Net.Http.Headers;
using System.Text.Json;

namespace Platform.Infrastructure.Integration;

// Body verification only. Fetching, current trust/approval, endpoint binding,
// expiry and the guarded health/activation transaction are separate duties.
internal static class InstallationHealthVerifier
{
    internal static bool IsHealthy(int status,string? contentType,ReadOnlyMemory<byte> body)
    {
        if (status!=200 || body.Length is <1 or >4096 || !MediaTypeHeaderValue.TryParse(contentType,out var media) ||
            !string.Equals(media.MediaType,"application/json",StringComparison.OrdinalIgnoreCase) ||
            media.Parameters.Any(parameter => !string.Equals(parameter.Name,"charset",StringComparison.OrdinalIgnoreCase)) ||
            media.Parameters.Count(parameter => string.Equals(parameter.Name,"charset",StringComparison.OrdinalIgnoreCase))>1 ||
            (media.CharSet is not null && !string.Equals(media.CharSet.Trim('"'),"utf-8",StringComparison.OrdinalIgnoreCase))) return false;
        try
        {
            using var document=JsonDocument.Parse(body,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=2 });
            var root=document.RootElement;
            return root.ValueKind==JsonValueKind.Object && root.GetPropertyCount()==1 && root.TryGetProperty("status",out var value) &&
                value.ValueKind==JsonValueKind.String && value.GetString()=="ok";
        }
        catch (JsonException) { return false; }
    }
}
