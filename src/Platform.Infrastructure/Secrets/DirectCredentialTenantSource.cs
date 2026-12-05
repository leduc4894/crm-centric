using System.Runtime.CompilerServices;
using Npgsql;
using NpgsqlTypes;

namespace Platform.Infrastructure.Secrets;

// Only UUIDs are exposed; pages release the database connection before processing tenants.
public sealed class DirectCredentialTenantSource(NpgsqlDataSource database, int pageSize = 100)
{
    public async IAsyncEnumerable<Guid> EnumerateAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (pageSize is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(pageSize));
        Guid? cursor = null;
        while (true)
        {
            var page=new List<Guid>(pageSize);
            await using (var db=await database.OpenConnectionAsync(ct))
            await using (var query=new NpgsqlCommand("SELECT id FROM platform.list_direct_worker_tenants($1,$2)",db))
            {
                query.Parameters.Add(new NpgsqlParameter { NpgsqlDbType=NpgsqlDbType.Uuid,Value=(object?)cursor ?? DBNull.Value });
                query.Parameters.AddWithValue(pageSize);
                await using var rows=await query.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct)) page.Add(rows.GetGuid(0));
            }
            foreach (var tenant in page) yield return tenant;
            if (page.Count<pageSize) yield break;
            cursor=page[^1];
        }
    }
}
