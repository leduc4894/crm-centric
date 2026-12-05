using Npgsql;

namespace Platform.Infrastructure.Integrations;

internal sealed class ChallengeDatabase(NpgsqlDataSource database)
{
    internal async Task<T> InTenantAsync<T>(Guid tenant, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> callback, CancellationToken cancellation)
    {
        await using var conn = await database.OpenConnectionAsync(cancellation);
        await using var tx = await conn.BeginTransactionAsync(cancellation);
        await using var selector = Query(conn, tx, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        await selector.ExecuteScalarAsync(cancellation);
        var value = await callback(conn, tx);
        await tx.CommitAsync(CancellationToken.None);
        return value;
    }

    internal static NpgsqlCommand Query(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, conn, tx);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return command;
    }
}
