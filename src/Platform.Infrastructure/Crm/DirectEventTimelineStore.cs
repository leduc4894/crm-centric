using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;

namespace Platform.Infrastructure.Crm;

internal sealed record AttachResult(string Reason, Guid? TimelineEntryId = null);

internal sealed class DirectEventTimelineStore(string connectionString,
    Func<Guid, Guid, Guid, string, CancellationToken, Task<DirectInboxTransitResult>> decrypt)
{
    private sealed class Snapshot
    {
        public required Guid Token, Connection;
        public required string Cipher, Source, Type, Pointer;
        public required byte[] Hash;
    }

    private async Task<T> InTenant<T>(Guid tenant, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> operation, CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var context = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", db, tx);
        context.Parameters.AddWithValue(tenant.ToString("D"));
        await context.ExecuteNonQueryAsync(ct);
        var result = await operation(db, tx);
        await tx.CommitAsync(ct);
        return result;
    }

    internal async Task<AttachResult> AttachAsync(Guid tenant, Guid inbox, Guid contact, long expected,
        string issuer, string subject, string correlation, CancellationToken ct)
    {
        try
        {
            Snapshot? snapshot = null;
            var existing = await InTenant<AttachResult?>(tenant, async (db, tx) =>
            {
                await using var cmd = new NpgsqlCommand("""
                    SELECT b.* FROM platform.begin_direct_attachment($1,$2,$3,$4) b
                    WHERE EXISTS (SELECT FROM crm.contacts c WHERE (c.tenant_id,c.id)=($1,$5))
                    """, db, tx);
                foreach (var value in new object[] { tenant, inbox, issuer, subject, contact }) cmd.Parameters.AddWithValue(value);
                await using var rows = await cmd.ExecuteReaderAsync(ct);
                if (!await rows.ReadAsync(ct)) return new("NOT_FOUND");
                if (!rows.IsDBNull(7)) return rows.GetGuid(7) == contact ? new("OK", rows.GetGuid(8)) : new("EVENT_ALREADY_ATTACHED");
                if (rows.IsDBNull(0) || rows.IsDBNull(2)) return new("EVENT_REVIEW_UNAVAILABLE");
                snapshot = new()
                {
                    Token = rows.GetGuid(0),
                    Connection = rows.GetGuid(1),
                    Cipher = rows.GetString(2),
                    Source = rows.GetString(3),
                    Type = rows.GetString(4),
                    Pointer = rows.GetString(5),
                    Hash = rows.GetFieldValue<byte[]>(6)
                };
                return null;
            }, ct);
            if (existing is not null) return existing;
            var review = snapshot!;
            var decrypted = await decrypt(tenant, review.Connection, inbox, review.Cipher, ct);
            if (decrypted.Plaintext is not { } bytes) return new("EVENT_REVIEW_UNAVAILABLE");
            try
            {
                if (!decrypted.Success || !CryptographicOperations.FixedTimeEquals(review.Hash, SHA256.HashData(bytes)))
                    return new("EVENT_REVIEW_UNAVAILABLE");
                using var document = JsonDocument.Parse(bytes);
                var root = document.RootElement;
                if (root.GetProperty("source").GetString() != review.Source || root.GetProperty("type").GetString() != review.Type)
                    return new("EVENT_REVIEW_UNAVAILABLE");
                var time = root.GetProperty("time").GetString()!;
                var email = DirectEventPayloadValidator.ReadEmail(root.GetProperty("data"), review.Pointer)?.Trim(' ');
                if (email is not null && !ContactEmail.IsValid(email)) email = null;
                return await InTenant<AttachResult>(tenant, async (db, tx) =>
                {
                    await using var cmd = new NpgsqlCommand("SELECT * FROM platform.finish_direct_attachment($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)", db, tx);
                    foreach (var value in new object[]{tenant,inbox,contact,expected,issuer,subject,correlation,review.Token,
                        SHA256.HashData(Encoding.UTF8.GetBytes(review.Cipher))}) cmd.Parameters.AddWithValue(value);
                    cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)email ?? DBNull.Value });
                    cmd.Parameters.AddWithValue(time);
                    await using var rows = await cmd.ExecuteReaderAsync(ct);
                    if (!await rows.ReadAsync(ct)) return new("EVENT_REVIEW_UNAVAILABLE");
                    return new(rows.GetString(0), rows.IsDBNull(1) ? null : rows.GetGuid(1));
                }, ct);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege) { return new("TENANT_ACCESS_DENIED"); }
        catch (Exception ex) when (ex is NpgsqlException or IOException or TimeoutException or OperationCanceledException or
            HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or CryptographicException or
            UnauthorizedAccessException or FormatException or ArgumentException)
        { return new("EVENT_REVIEW_UNAVAILABLE"); }
    }
}
