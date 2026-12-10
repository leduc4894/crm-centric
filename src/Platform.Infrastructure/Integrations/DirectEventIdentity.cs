using System.Text.Json;

namespace Platform.Infrastructure.Integrations;

// Extract only the identity needed for duplicate lookup. Do not apply the
// current envelope or catalog schema to an event that may already be accepted.
internal enum DirectEventIdentityStatus { Valid, Invalid, HeaderIdMismatch }

internal sealed record DirectEventIdentity(string Source, string Id)
{
    internal static bool TryParse(byte[] body, string headerId, out DirectEventIdentity? identity) =>
        Parse(body,headerId,out identity)==DirectEventIdentityStatus.Valid;

    internal static DirectEventIdentityStatus Parse(byte[] body, string headerId, out DirectEventIdentity? identity)
    {
        identity = null;
        if (body.Length is 0 or > 262144) return DirectEventIdentityStatus.Invalid;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 64
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("source", out var sourceValue) || sourceValue.ValueKind != JsonValueKind.String)
                return DirectEventIdentityStatus.Invalid;
            string id, source;
            try
            {
                id = idValue.GetString()!;
                source = sourceValue.GetString()!;
            }
            catch (InvalidOperationException) { return DirectEventIdentityStatus.Invalid; } // Malformed escaped UTF-16.
            if (id.Length is < 1 or > 128 || source.Length == 0 ||
                id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or ':' or '-')))
                return DirectEventIdentityStatus.Invalid;
            if (id != headerId) return DirectEventIdentityStatus.HeaderIdMismatch;
            identity = new(source, id);
            return DirectEventIdentityStatus.Valid;
        }
        catch (JsonException) { return DirectEventIdentityStatus.Invalid; }
    }
}
