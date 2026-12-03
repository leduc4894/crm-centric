using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Platform.Infrastructure.Integrations;

// Key material is provisioned and checked separately; callers must not use an
// unchecked key for admission or recreate it when unavailable.
internal static class DirectInboxDedupKey
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly byte[] Domain = "crm-direct-inbox-dedup-v1"u8.ToArray();

    internal static byte[] Compute(ReadOnlySpan<byte> key, Guid tenant, Guid connection, string source, string eventId)
    {
        if (key.Length < 32) throw new ArgumentException("A provisioned dedup key is required.", nameof(key));
        if (tenant == Guid.Empty || connection == Guid.Empty || string.IsNullOrEmpty(source) || string.IsNullOrEmpty(eventId))
            throw new ArgumentException("A complete dedup identity is required.");
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        Append(hmac, Domain);
        Append(hmac, Utf8.GetBytes(tenant.ToString("D")));
        Append(hmac, Utf8.GetBytes(connection.ToString("D")));
        Append(hmac, Utf8.GetBytes(source));
        Append(hmac, Utf8.GetBytes(eventId));
        return hmac.GetHashAndReset();
    }

    // Store only this domain-separated verification value after secure, independent
    // operator provisioning. An absent record must never trigger auto-bootstrap.
    internal static byte[] Fingerprint(ReadOnlySpan<byte> key)
    {
        if (key.Length < 32) throw new ArgumentException("A provisioned dedup key is required.", nameof(key));
        return HMACSHA256.HashData(key, "crm-direct-inbox-dedup-fingerprint-v1"u8);
    }

    internal static bool MatchesFingerprint(ReadOnlySpan<byte> key, ReadOnlySpan<byte> expected)
    {
        if (key.Length < 32 || expected.Length != 32) return false;
        return CryptographicOperations.FixedTimeEquals(Fingerprint(key), expected);
    }

    private static void Append(IncrementalHash hmac, ReadOnlySpan<byte> part)
    {
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(length, part.Length);
        hmac.AppendData(length);
        hmac.AppendData(part);
    }
}
