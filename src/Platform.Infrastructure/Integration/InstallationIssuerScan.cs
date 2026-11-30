using Npgsql;
using NpgsqlTypes;
using Platform.Infrastructure.Persistence;

namespace Platform.Infrastructure.Integration;

internal sealed record InstallationIssuerPage(Guid? NextCursor,IReadOnlyList<Guid> Tenants);

internal static class InstallationIssuerScan
{
    internal static async Task<InstallationIssuerPage> ReadPageAsync(NpgsqlConnection connection,string role,string applicationRole,Guid? cursor,int limit,CancellationToken ct)
    {
        if (limit is <1 or >100) throw new ArgumentOutOfRangeException(nameof(limit));
        await DatabaseRoleGrants.ValidateInstallationIssuerRuntimeSelfAsync(connection,role,applicationRole,ct);
        var tenants=new List<Guid>(limit);
        await using var command=new NpgsqlCommand("SELECT tenant_id FROM platform.list_issuer_preparation_tenants($1,$2)",connection);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType=NpgsqlDbType.Uuid,Value=cursor is null ? DBNull.Value : cursor.Value });
        command.Parameters.AddWithValue(limit);
        await using var reader=await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) tenants.Add(reader.GetGuid(0));
        return new(tenants.Count==limit ? tenants[^1] : null,tenants);
    }
}
