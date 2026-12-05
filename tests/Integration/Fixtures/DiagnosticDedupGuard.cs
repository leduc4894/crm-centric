using System.Security.Cryptography;
using Npgsql;

namespace Platform.Infrastructure.Integrations;


// The reader returns a newly owned key buffer. Never bootstrap or repair the
// authority here: a missing row and a mismatched key must both fail closed.
internal sealed class DiagnosticDedupGuard(NpgsqlDataSource database, Func<CancellationToken, Task<byte[]?>> readKey)
{
    internal async Task<DirectInboxDedupResult> ComputeAsync(Guid tenant, Guid connection, string source, string eventId, CancellationToken ct)
    {
        static DirectInboxDedupResult Fail() => new(false, "INBOX_DEDUP_UNAVAILABLE", Guid.NewGuid());
        byte[]? key = null;
        try
        {
            await using var command = database.CreateCommand("SELECT key_version, fingerprint FROM platform.read_direct_inbox_dedup_authority()");
            await using var rows = await DirectInboxPhaseTrace.Await("guard-query",()=>command.ExecuteReaderAsync(ct));
            if (!await DirectInboxPhaseTrace.Await("guard-read",()=>rows.ReadAsync(ct)) || rows.GetInt32(0) != 1) return Fail();
            var fingerprint = rows.GetFieldValue<byte[]>(1);
            if (await DirectInboxPhaseTrace.Await("guard-read",()=>rows.ReadAsync(ct))) return Fail();
            await rows.DisposeAsync();
            key = await DirectInboxPhaseTrace.Await("guard-provider",()=>readKey(ct));
            if (key is null || !DirectInboxDedupKey.MatchesFingerprint(key, fingerprint)) return Fail();
            return new(true, "OK", Guid.NewGuid(), DirectInboxDedupKey.Compute(key, tenant, connection, source, eventId));
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or IOException or HttpRequestException or ArgumentException)
        { return Fail(); }
        finally { if (key is not null) CryptographicOperations.ZeroMemory(key); }
    }
}
