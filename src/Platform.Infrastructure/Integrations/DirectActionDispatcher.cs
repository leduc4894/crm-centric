using Npgsql;

namespace Platform.Infrastructure.Integrations;

internal sealed record DirectActionClaim(Guid ActionId, Guid LeaseToken);
internal sealed class DirectActionDispatchException(string reason, Guid correlation) : Exception(reason)
{
    internal Guid CorrelationId { get; } = correlation;
}

// Construct only with a restricted worker identity authorized for the server-selected tenant.
internal sealed class DirectActionDispatcher(NpgsqlDataSource database)
{
    internal async Task<DirectActionClaim?> ClaimAsync(Guid tenantId, string workerId, TimeSpan lease, CancellationToken ct)
    {
        if (tenantId == Guid.Empty || string.IsNullOrWhiteSpace(workerId) || workerId.Length > 128 ||
            lease.TotalSeconds is < 1 or > 300 || lease.TotalSeconds != Math.Truncate(lease.TotalSeconds))
            throw new DirectActionDispatchException("DIRECT_ACTION_LEASE_ARGUMENT_INVALID",Guid.NewGuid());
        try
        {
            await using var connection=await database.OpenConnectionAsync(ct);
            await using var transaction=await connection.BeginTransactionAsync(ct);
            await using(var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",connection,transaction))
            {setting.Parameters.AddWithValue(tenantId.ToString());await setting.ExecuteNonQueryAsync(ct);}
            await using var command=new NpgsqlCommand("SELECT action_id,lease_token FROM platform.claim_direct_action($1,$2,$3)",connection,transaction);
            command.Parameters.AddWithValue(tenantId);command.Parameters.AddWithValue(workerId);command.Parameters.AddWithValue((int)lease.TotalSeconds);
            DirectActionClaim? result=null;
            await using(var reader=await command.ExecuteReaderAsync(ct))
            {
                if(await reader.ReadAsync(ct)) result=new(reader.GetGuid(0),reader.GetGuid(1));
                if(await reader.ReadAsync(ct)) throw new DirectActionDispatchException("DIRECT_ACTION_STORAGE_UNAVAILABLE",Guid.NewGuid());
            }
            await transaction.CommitAsync(ct);
            return result;
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception ex) when(ex is NpgsqlException or IOException or TimeoutException)
        {throw new DirectActionDispatchException("DIRECT_ACTION_STORAGE_UNAVAILABLE",Guid.NewGuid());}
    }
}
