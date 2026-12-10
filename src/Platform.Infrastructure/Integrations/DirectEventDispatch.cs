using Npgsql;

namespace Platform.Infrastructure.Integrations;

// The future adapter is responsible for producing receipts only after durable,
// idempotent admission. This boundary is internal and not registered at runtime.
internal sealed record TriggerReceipt(Guid TenantId, Guid InboxId, Guid WorkflowId, int WorkflowVersion);
internal sealed record TriggerLease(Guid InboxId, Guid WorkflowId, int WorkflowVersion, Guid LeaseToken);

internal sealed class DirectEventDispatch(NpgsqlDataSource database, bool restrictedWorker = false)
{
    internal async Task<TriggerLease?> ClaimAsync(Guid tenantId, string workerId, TimeSpan lease, CancellationToken ct)
    {
        if (tenantId == Guid.Empty || string.IsNullOrEmpty(workerId) || workerId.Length > 128 ||
            lease.Ticks % TimeSpan.TicksPerSecond != 0 || lease.TotalSeconds < 1 || lease.TotalSeconds > 300)
            throw new ArgumentException("DIRECT_LEASE_ARGUMENT_INVALID");
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await SetTenant(connection, transaction, tenantId, ct);
        await using var command = new NpgsqlCommand(restrictedWorker ? "SELECT inbox_id,workflow_id,workflow_version,lease_token FROM platform.dispatch_direct_event_claim($1,$2,$3)" : "SELECT inbox_id,workflow_id,workflow_version,lease_token FROM integration.claim_direct_event_work($1,$2,$3)", connection, transaction);
        command.Parameters.AddWithValue(tenantId); command.Parameters.AddWithValue(workerId); command.Parameters.AddWithValue((int)lease.TotalSeconds);
        TriggerLease? result;
        await using (var reader = await command.ExecuteReaderAsync(ct))
            result = await reader.ReadAsync(ct) ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetGuid(3)) : null;
        await transaction.CommitAsync(ct);
        return result;
    }

    internal async Task<bool> CompleteAsync(Guid tenantId, Guid inboxId, Guid workflowId, int workflowVersion,
        Guid leaseToken, TriggerReceipt? receipt, CancellationToken ct)
    {
        if (receipt is null || receipt.TenantId != tenantId || receipt.InboxId != inboxId ||
            receipt.WorkflowId != workflowId || receipt.WorkflowVersion != workflowVersion) return false;
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await SetTenant(connection, transaction, tenantId, ct);
        await using var command = new NpgsqlCommand(restrictedWorker ? "SELECT platform.dispatch_direct_event_complete($1,$2,$3,$4,$5)" : "SELECT integration.complete_direct_event_work($1,$2,$3,$4,$5)", connection, transaction);
        command.Parameters.AddWithValue(tenantId); command.Parameters.AddWithValue(inboxId); command.Parameters.AddWithValue(workflowId);
        command.Parameters.AddWithValue(workflowVersion); command.Parameters.AddWithValue(leaseToken);
        var result = (bool)(await command.ExecuteScalarAsync(ct))!;
        await transaction.CommitAsync(ct);
        return result;
    }

    internal async Task<ProtectedTriggerPayload?> ReadPayloadAsync(Guid tenantId, TriggerLease lease, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await SetTenant(connection, transaction, tenantId, ct);
        await using var command = new NpgsqlCommand(restrictedWorker ? "SELECT connection_id,ciphertext FROM platform.dispatch_direct_event_payload($1,$2,$3,$4,$5)" : "SELECT connection_id,ciphertext FROM integration.read_direct_event_lease_payload($1,$2,$3,$4,$5)", connection, transaction);
        command.Parameters.AddWithValue(tenantId); command.Parameters.AddWithValue(lease.InboxId); command.Parameters.AddWithValue(lease.WorkflowId);
        command.Parameters.AddWithValue(lease.WorkflowVersion); command.Parameters.AddWithValue(lease.LeaseToken);
        ProtectedTriggerPayload? result;
        await using (var reader = await command.ExecuteReaderAsync(ct))
            result = await reader.ReadAsync(ct) ? new(reader.GetGuid(0), reader.GetString(1)) : null;
        await transaction.CommitAsync(ct);
        return result;
    }

    private static async Task SetTenant(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenant, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", connection, transaction);
        command.Parameters.AddWithValue(tenant.ToString("D"));
        await command.ExecuteNonQueryAsync(ct);
    }
}

// Ciphertext must not be logged.
internal sealed record ProtectedTriggerPayload(Guid ConnectionId, string Ciphertext)
{
    public override string ToString() => "ProtectedTriggerPayload { redacted }";
}
