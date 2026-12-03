using System.Security.Cryptography;
using Npgsql;

namespace Platform.Infrastructure.Integrations;

internal sealed record DirectInboxDedupResult(bool Success, string Reason, Guid CorrelationId, byte[]? Digest = null)
{
    public override string ToString() => $"DirectInboxDedupResult {{ Success = {Success}, Reason = {Reason}, CorrelationId = {CorrelationId} }}";
}

// The reader returns a newly owned key buffer. Never bootstrap or repair the
// authority here: a missing row and a mismatched key must both fail closed.
internal sealed class DirectInboxDedupGuard(NpgsqlDataSource database, Func<CancellationToken, Task<byte[]?>> readKey)
{
    internal async Task<DirectInboxDedupResult> ComputeAsync(Guid tenant, Guid connection, string source, string eventId, CancellationToken ct)
    {
        static DirectInboxDedupResult Fail() => new(false, "INBOX_DEDUP_UNAVAILABLE", Guid.NewGuid());
        byte[]? key = null;
        try
        {
            byte[] fingerprint;
            await using (var dbConnection = await database.OpenConnectionAsync(ct))
            await using (var command = new NpgsqlCommand("SELECT key_version, fingerprint FROM platform.read_direct_inbox_dedup_authority()", dbConnection))
            await using (var rows = await command.ExecuteReaderAsync(ct))
            {
                if (!await rows.ReadAsync(ct) || rows.GetInt32(0) != 1) return Fail();
                fingerprint = rows.GetFieldValue<byte[]>(1);
                if (await rows.ReadAsync(ct)) return Fail();
            }
            key = await readKey(ct);
            if (key is null || !DirectInboxDedupKey.MatchesFingerprint(key, fingerprint)) return Fail();
            return new(true, "OK", Guid.NewGuid(), DirectInboxDedupKey.Compute(key, tenant, connection, source, eventId));
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or IOException or HttpRequestException or ArgumentException or InvalidOperationException)
        { return Fail(); }
        finally { if (key is not null) CryptographicOperations.ZeroMemory(key); }
    }
}
