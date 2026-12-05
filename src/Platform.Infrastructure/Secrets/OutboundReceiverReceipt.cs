using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using NSec.Cryptography;

namespace Platform.Infrastructure.Secrets;

internal static class OutboundReceiverReceipt
{
    private static readonly string[] SignedFields = ["operationId", "tenantId", "installationId",
        "enrollmentRevision", "purpose", "issuer", "clientId", "audience", "scopes", "nonce", "tokenSha256", "expiresAt"];

    // Expected fields come from the enrolled registration, reserved attempt and verified token.
    internal static bool Verify(JsonObject receipt, JsonObject expected, byte[] receiverKey, long now)
    {
        if (receiverKey.Length != 32 || expected.Count != SignedFields.Length + 1 || receipt.Count != expected.Count + 1
            || expected["version"] is not JsonValue version || !version.TryGetValue<int>(out var v) || v != 1
            || !JsonNode.DeepEquals(receipt["version"], version)
            || expected["expiresAt"] is not JsonValue deadline || !deadline.TryGetValue<long>(out var expires) || now >= expires
            || receipt["signature"] is not JsonValue signature || !signature.TryGetValue<string>(out var encoded)
            || encoded.Length != 86 || encoded.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            return false;

        var message = new StringBuilder("crm-outbound-receipt-v1\n");
        foreach (var field in SignedFields)
        {
            var value = expected[field];
            if (value is null || !JsonNode.DeepEquals(receipt[field], value)) return false;
            string line;
            if (field == "scopes")
            {
                if (value is not JsonArray scopes || scopes.Count is < 1 or > 64) return false;
                var names = new List<string>(scopes.Count);
                foreach (var node in scopes)
                {
                    if (node is not JsonValue scope || !scope.TryGetValue<string>(out var name)
                        || name.Length == 0 || name.Any(char.IsWhiteSpace)
                        || (names.Count > 0 && string.CompareOrdinal(names[^1], name) >= 0)) return false;
                    names.Add(name);
                }
                line = string.Join(' ', names);
            }
            else if (field is "expiresAt" or "enrollmentRevision")
            {
                if (value is not JsonValue number || !number.TryGetValue<long>(out var n) || n < 1) return false;
                line = n.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var content)) return false;
                line = content;
            }
            if (line.Length == 0 || line.Any(c => c < ' ' || c > '~')) return false;
            message.Append(line).Append('\n');
        }
        var bytes = Convert.FromBase64String(encoded.Replace('-', '+').Replace('_', '/') + "==");
        if (Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_') != encoded) return false;
        return PublicKey.TryImport(SignatureAlgorithm.Ed25519, receiverKey, KeyBlobFormat.RawPublicKey, out var key)
            && SignatureAlgorithm.Ed25519.Verify(key, Encoding.ASCII.GetBytes(message.ToString()), bytes);
    }
}
