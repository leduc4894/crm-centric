using Npgsql;

namespace Platform.Infrastructure.Integrations;

public sealed record DirectConnection(Guid Id, string Name, string BaseUrl, string State, long Version);

public static class DirectConnectionStore
{
    public static async Task<List<DirectConnection>> ListAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid tenant,
        Guid? cursor, int limit, string issuer, string subject, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT * FROM platform.list_direct_connections($1,$2,$3,$4,$5)", db, tx);
        cmd.Parameters.AddWithValue(tenant);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, Value = (object?)cursor ?? DBNull.Value });
        cmd.Parameters.AddWithValue(limit);
        cmd.Parameters.AddWithValue(issuer);
        cmd.Parameters.AddWithValue(subject);
        var items = new List<DirectConnection>();
        await using var row = await cmd.ExecuteReaderAsync(ct);
        while (await row.ReadAsync(ct)) items.Add(new(row.GetGuid(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetInt64(4)));
        return items;
    }
    public static async Task<Guid> CreateAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid tenant,
        string name, string url, string issuer, string subject, string correlation, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT platform.create_direct_connection($1,$2,$3,$4,$5,$6)", db, tx);
        foreach (object value in new object[] { tenant, name, url, issuer, subject, correlation })
            cmd.Parameters.Add(new NpgsqlParameter { Value = value });
        return (Guid)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public static async Task<DirectConnection?> ReadAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid tenant,
        Guid id, string issuer, string subject, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT * FROM platform.read_direct_connection($1,$2,$3,$4)", db, tx);
        foreach (object value in new object[] { tenant, id, issuer, subject })
            cmd.Parameters.Add(new NpgsqlParameter { Value = value });
        await using var row = await cmd.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) ? new(id, row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt64(3)) : null;
    }
}
