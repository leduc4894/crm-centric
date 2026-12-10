using Microsoft.Extensions.Logging;
using Npgsql;

namespace Platform.Infrastructure.Integrations;

// Tenant pages are selected by the authenticated worker's database authority.
internal sealed class DirectActionWorker(NpgsqlDataSource database, Func<DirectActionDispatcher> dispatcherFactory, ILogger<DirectActionWorker> logger)
{
    private readonly string workerId=Guid.NewGuid().ToString("N");
    private Guid? cursor;
    internal async Task RunOnceAsync(CancellationToken ct)
    {
        var tenants=new List<Guid>();
        await using(var connection=await database.OpenConnectionAsync(ct))
        await using(var command=new NpgsqlCommand("SELECT id FROM platform.list_direct_action_worker_tenants($1,100)",connection))
        {
            command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Uuid, Value=(object?)cursor ?? DBNull.Value });
            await using var reader=await command.ExecuteReaderAsync(ct);
            while(await reader.ReadAsync(ct)) tenants.Add(reader.GetGuid(0));
        }
        var dispatcher=dispatcherFactory();
        foreach(var tenant in tenants)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using(var connection=await database.OpenConnectionAsync(ct))
                await using(var tx=await connection.BeginTransactionAsync(ct))
                {
                    await using(var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",connection,tx))
                    {setting.Parameters.AddWithValue(tenant.ToString());await setting.ExecuteNonQueryAsync(ct);}
                    await using(var recover=new NpgsqlCommand("SELECT platform.recover_direct_action_batch($1,20)",connection,tx))
                    {recover.Parameters.AddWithValue(tenant);await recover.ExecuteScalarAsync(ct);}
                    await tx.CommitAsync(ct);
                }
                var lease=await dispatcher.ClaimAsync(tenant,workerId,TimeSpan.FromSeconds(60),ct);
                if(lease is not null)
                {
                    var result=await dispatcher.DispatchAsync(tenant,lease.ActionId,lease.LeaseToken,ct);
                    if(result.Status is not ("succeeded" or "terminal_failed" or "outcome_unknown"))
                        logger.LogWarning("Direct action worker requires attention {Reason} {CorrelationId}",result.Reason,result.CorrelationId);
                }
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch(Exception ex) when(ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            {logger.LogWarning("Direct action worker requires attention {Reason} {CorrelationId}","DIRECT_ACTION_WORKER_UNAVAILABLE",Guid.NewGuid());}
            cursor=tenant;
        }
        if(tenants.Count<100) cursor=null;
    }
}
