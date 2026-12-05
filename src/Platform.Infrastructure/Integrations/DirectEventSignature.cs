using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Platform.Infrastructure.Integrations;

// Verifies a previously bound key. Transport, tenant binding and revocation are
// separate checks and must complete before the request can be admitted.
internal static class DirectEventSignature
{
    internal static bool Verify(byte[] key, string connection, string keyId, string timestamp,
        string eventId, string version, string signature, byte[] body, long now)
    {
        if (key.Length != 32 || body.Length > 262144 ||
            !Guid.TryParseExact(connection, "D", out var id) || connection != id.ToString("D") ||
            !Characters(keyId, 64, c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ||
            !Characters(eventId, 128, c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':') ||
            !CanonicalNumber(timestamp, 19, true) ||
            !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            Math.Abs((decimal)seconds - now) > 300 || !CanonicalNumber(version, 9, false) ||
            signature.Length != 67 || !signature.StartsWith("v1=", StringComparison.Ordinal) ||
            signature.AsSpan(3).ContainsAnyExcept("0123456789abcdef")) return false;

        var prefix = Encoding.UTF8.GetBytes($"crm-direct-webhook-v1\nPOST\n/api/v1/integrations/direct-events\n{connection}\n{keyId}\n{timestamp}\n{eventId}\n{version}\n");
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        mac.AppendData(prefix);
        mac.AppendData(body);
        Span<byte> expected = stackalloc byte[32];
        if (!mac.TryGetHashAndReset(expected, out var written) || written != expected.Length) return false;
        var supplied = Convert.FromHexString(signature[3..]);
        return CryptographicOperations.FixedTimeEquals(expected, supplied);
    }

    private static bool CanonicalNumber(string value, int max, bool allowZero) =>
        value.Length > 0 && value.Length <= max && (value[0] != '0' || (allowZero && value.Length == 1)) &&
        value.All(char.IsAsciiDigit);

    private static bool Characters(string value, int max, Func<char, bool> allowed) =>
        value.Length > 0 && value.Length <= max && value.All(allowed);
}
