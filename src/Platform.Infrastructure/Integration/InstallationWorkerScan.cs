using Npgsql;

namespace Platform.Infrastructure.Integration;

// Internal scheduling primitive only. No production scheduler or network is registered.
internal static class InstallationWorkerScan
{
    internal static async Task<Guid?> ScanAsync(NpgsqlConnection connection, Guid? after, int limit,
        Func<Guid, Guid, long, CancellationToken, Task> process, CancellationToken ct)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var tenants = new List<Guid>();
        await using (var command = new NpgsqlCommand("SELECT tenant_id FROM platform.list_installation_work_tenants(@after,@limit)", connection))
        {
            command.Parameters.AddWithValue("after", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)after ?? DBNull.Value);
            command.Parameters.AddWithValue("limit", limit);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) tenants.Add(reader.GetGuid(0));
        }
        foreach (var tenant in tenants)
        {
            ct.ThrowIfCancellationRequested();
            await using (var expire = new NpgsqlCommand("SELECT platform.expire_installation_work(@tenant)", connection))
            {
                expire.Parameters.AddWithValue("tenant", tenant);
                await expire.ExecuteScalarAsync(ct);
            }
            Guid work; long token;
            await using (var claim = new NpgsqlCommand("SELECT work_id,claim_token FROM platform.claim_installation_work(@tenant)", connection))
            {
                claim.Parameters.AddWithValue("tenant", tenant);
                await using var reader = await claim.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) continue;
                work = reader.GetGuid(0); token = reader.GetInt64(1);
            }
            await process(tenant, work, token, ct);
        }
        return tenants.Count == 0 ? null : tenants[^1];
    }
}
