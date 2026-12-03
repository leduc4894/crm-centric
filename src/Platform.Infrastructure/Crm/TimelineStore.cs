using System.Text;
using System.Globalization;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;

namespace Platform.Infrastructure.Crm;

public sealed record TimelineEntry(Guid Id, Guid ContactId, Guid? InboxId, string Source, string Type, [property: JsonIgnore] DateTime OccurredAt, string Summary,
    [property: JsonIgnore] string? AdmittedTime = null)
{
    [JsonPropertyName("occurredAt")]
    public string DisplayTime => AdmittedTime ?? OccurredAt.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", System.Globalization.CultureInfo.InvariantCulture);
}

public static class TimelineStore
{
    public static async Task<List<TimelineEntry>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid tenant,
        Guid contact, DateTime? anchorTime, Guid? anchorId, int count, CancellationToken ct)
    {
        // Legacy cursors may refer to notes deleted before positions were backfilled.
        string? legacyPosition = null;
        if (anchorTime is {} stamp)
        {
            var minutes = stamp.Ticks / TimeSpan.TicksPerMinute + 1440;
            legacyPosition = minutes.ToString("D10", CultureInfo.InvariantCulture)
                + stamp.ToString("ssFFFFFF", CultureInfo.InvariantCulture);
        }
        await using var cmd = new NpgsqlCommand("""
            WITH anchor AS (
              SELECT coalesce((SELECT sort_key FROM crm.timeline_positions
                WHERE (tenant_id,contact_id,entry_id)=(@tenant,@contact,@id)),@legacy) COLLATE "C" AS key
            )
            SELECT e.id,e.contact_id,e.inbox_id,e.source,e.type,e.occurred_at,e.summary,e.admitted_time
              FROM crm.timeline_positions p
              JOIN crm.timeline_entries e ON (e.tenant_id,e.contact_id,e.id)=(p.tenant_id,p.contact_id,p.entry_id)
              CROSS JOIN anchor a
              WHERE p.tenant_id=@tenant AND p.contact_id=@contact
                AND (a.key IS NULL OR (left(p.sort_key,24),p.sort_key,p.entry_id)<(left(a.key,24),a.key,@id))
              ORDER BY left(p.sort_key,24) DESC,p.sort_key DESC,p.entry_id DESC LIMIT @count
            """, connection, tx);
        cmd.Parameters.AddWithValue("tenant", tenant);
        cmd.Parameters.AddWithValue("contact", contact);
        cmd.Parameters.AddWithValue("legacy", NpgsqlDbType.Text, (object?)legacyPosition ?? DBNull.Value);
        cmd.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, (object?)anchorId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("count", count);
        var rows = new List<TimelineEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.GetString(3), reader.GetString(4), reader.GetDateTime(5), Encoding.UTF8.GetString(reader.GetFieldValue<byte[]>(6)), reader.IsDBNull(7) ? null : reader.GetString(7)));
        return rows;
    }

    public static async Task<(TimelineEntry Entry, long Version)?> CreateNoteAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid tenant, Guid contact, string issuer, string subject, long expected, string correlation, string text, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT * FROM platform.create_contact_note($1,$2,$3,$4,$5,$6,$7)", connection, tx);
        foreach (var value in new object[] { tenant, contact, issuer, subject, expected, correlation, text.Split('\0') })
            cmd.Parameters.Add(new NpgsqlParameter { Value = value });
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return (new(reader.GetGuid(0), contact, null, "crm", "crm.note.created.v1", reader.GetDateTime(1), text), reader.GetInt64(2));
    }
}
