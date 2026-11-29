using Npgsql;
using NpgsqlTypes;
using Platform.Infrastructure.Persistence;

namespace Platform.Infrastructure.Integration;

internal sealed record PendingInstallationDisable(Guid Tenant,Guid Installation,long Revision);
internal sealed record InstallationDisablePage(Guid? NextCursor,IReadOnlyList<PendingInstallationDisable> Items);

internal static class InstallationDisableScan
{
    internal static async Task<InstallationDisablePage> ReadPageAsync(NpgsqlConnection connection,string role,string appRole,Guid? cursor,int limit,CancellationToken ct)
    {
        if (limit is <1 or >100) throw new ArgumentOutOfRangeException(nameof(limit));
        await DatabaseRoleGrants.ValidateInstallationDisableRuntimeSelfAsync(connection,role,appRole,ct);
        var tenants=new List<Guid>(limit);
        await using (var command=new NpgsqlCommand("SELECT tenant_id FROM platform.list_installation_disable_tenants($1,$2)",connection))
        {
            command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType=NpgsqlDbType.Uuid,Value=cursor is null ? DBNull.Value : cursor.Value });
            command.Parameters.AddWithValue(limit);
            await using var reader=await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) tenants.Add(reader.GetGuid(0));
        }
        var items=new List<PendingInstallationDisable>();
        foreach (var tenant in tenants)
        {
            await using var command=new NpgsqlCommand("SELECT installation_id,requested_revision FROM platform.peek_installation_disable($1)",connection);
            command.Parameters.AddWithValue(tenant);
            await using var reader=await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) items.Add(new(tenant,reader.GetGuid(0),reader.GetInt64(1)));
        }
        return new(tenants.Count==limit ? tenants[^1] : null,items);
    }
}
