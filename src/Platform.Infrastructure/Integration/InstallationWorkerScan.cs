using System.Data;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Internal scheduling primitive only. No production scheduler or network is registered.
internal static class InstallationWorkerScan
{
    internal static async Task<Guid?> ScanAsync(NpgsqlDataSource source, Guid? after, int limit,
        Func<Guid, Guid, long, Guid, CancellationToken, Task> process, ILogger logger, CancellationToken ct, bool schemaWork = false)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        if (System.Transactions.Transaction.Current is not null)
            throw new BootstrapProcessingException("INSTALL_TRANSACTION_INVALID", Guid.NewGuid(), new InvalidOperationException("ambient transaction"));
        var tenants = new List<Guid>();
        await using var connection = await source.OpenConnectionAsync(ct);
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
            Guid work = default; long token = 0;
            var correlation = Guid.NewGuid();
            await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
            {
                var expireSql = schemaWork ? "SELECT platform.expire_installation_schema_work(@tenant)" : "SELECT platform.expire_installation_work(@tenant)";
                await using (var expire = new NpgsqlCommand(expireSql, connection, transaction))
                {
                    expire.Parameters.AddWithValue("tenant", tenant);
                    await expire.ExecuteScalarAsync(ct);
                }
                var claimSql = schemaWork ? "SELECT work_id,claim_token FROM platform.claim_installation_schema_work(@tenant)" : "SELECT work_id,claim_token FROM platform.claim_installation_work(@tenant)";
                await using (var claim = new NpgsqlCommand(claimSql, connection, transaction))
                {
                    claim.Parameters.AddWithValue("tenant", tenant);
                    await using var reader = await claim.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct)) { work = reader.GetGuid(0); token = reader.GetInt64(1); }
                }
                try { await transaction.CommitAsync(ct); }
                catch (Exception ex) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN", correlation, ex); }
            }
            if (work == Guid.Empty) continue;
            try { await process(tenant, work, token, correlation, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                var error = ex as BootstrapProcessingException ?? new BootstrapProcessingException("INSTALL_BOOTSTRAP_FAILED", correlation, ex);
                BootstrapFailureLogging.Write(logger, error);
                if (error.Reason is "INSTALL_COMMIT_UNKNOWN" or "INSTALL_GUARD_REJECTED" or "INSTALL_LEASE_LOST" or "INSTALL_LEASE_UNAVAILABLE") continue;
                var reason = error.Reason switch { "INSTALL_FETCH_TIMEOUT" => "INSTALL_FETCH_TIMEOUT", "INSTALL_FETCH_TRANSPORT" => "INSTALL_FETCH_TRANSPORT", "INSTALL_SIGNATURE_INVALID" => "INSTALL_SIGNATURE_INVALID", "INSTALL_MANIFEST_INVALID" => "INSTALL_MANIFEST_INVALID", _ => "INSTALL_INTERNAL_ERROR" };
                try
                {
                    var failureSql = schemaWork ? "SELECT platform.fail_installation_schema_work(@tenant,@work,@token,@reason)" : "SELECT platform.fail_installation_work(@tenant,@work,@token,@reason)";
                    await using var failure = new NpgsqlCommand(failureSql, connection);
                    failure.Parameters.AddWithValue("tenant", tenant); failure.Parameters.AddWithValue("work", work);
                    failure.Parameters.AddWithValue("token", token); failure.Parameters.AddWithValue("reason", reason);
                    if (await failure.ExecuteScalarAsync(ct) is not true)
                        BootstrapFailureLogging.Write(logger, new BootstrapProcessingException("INSTALL_FAILURE_NOT_RECORDED", correlation, new InvalidOperationException("guard rejected")));
                }
                catch (Exception failure) when (failure is NpgsqlException or TimeoutException)
                {
                    BootstrapFailureLogging.Write(logger, new BootstrapProcessingException("INSTALL_FAILURE_STORE_UNAVAILABLE", correlation, failure));
                }
            }
        }
        return tenants.Count == 0 ? null : tenants[^1];
    }
}
