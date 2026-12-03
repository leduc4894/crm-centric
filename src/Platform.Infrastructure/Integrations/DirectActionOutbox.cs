using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;
using Platform.Infrastructure.Secrets;

namespace Platform.Infrastructure.Integrations;

// Internal capability: only server-side tenant/connection authorities may create this intent.
internal sealed class DirectActionIntent(Guid tenantId, Guid connectionId, long connectionVersion, int catalogVersion,
    Guid operationId, Guid actionId, Guid? contactId, long? contactVersion, byte[] payloadHash, string ciphertext)
{
    internal Guid TenantId { get; } = tenantId;
    internal Guid ConnectionId { get; } = connectionId;
    internal long ConnectionVersion { get; } = connectionVersion;
    internal int CatalogVersion { get; } = catalogVersion;
    internal Guid OperationId { get; } = operationId;
    internal Guid ActionId { get; } = actionId;
    internal Guid? ContactId { get; } = contactId;
    internal long? ContactVersion { get; } = contactVersion;
    internal byte[] PayloadHash { get; } = payloadHash.ToArray();
    internal string Ciphertext { get; } = ciphertext;
    public override string ToString() => $"DirectActionIntent {{ ActionId = {ActionId} }}";
}
internal sealed record DirectActionPreparation(bool Success, string Reason, Guid CorrelationId, DirectActionIntent? Intent = null)
{
    public override string ToString() => $"DirectActionPreparation {{ Success = {Success}, Reason = {Reason}, CorrelationId = {CorrelationId} }}";
}
internal sealed record DirectActionEnqueueResult(string Status, string Reason, Guid CorrelationId, Guid? ActionId = null);

internal sealed class DirectActionOutbox(DirectActionTransit transit)
{
    // Called before beginning the business transaction; does not retain the plaintext.
    internal async Task<DirectActionPreparation> PrepareAsync(Guid tenant, Guid connection, long connectionVersion,
        int catalogVersion, Guid operationId, Guid? contact, long? contactVersion, byte[] body, CancellationToken ct)
    {
        if (tenant == Guid.Empty || connection == Guid.Empty || connectionVersion <= 0 || catalogVersion <= 0 || operationId == Guid.Empty ||
            (contact.HasValue != contactVersion.HasValue) || contact == Guid.Empty || contactVersion is <= 0 || body is null || body.Length > 256 * 1024)
            return new(false,"ACTION_ARGUMENT_INVALID",Guid.NewGuid());
        var action = Guid.NewGuid(); var snapshot = body.ToArray();
        try
        {
            var hash = SHA256.HashData(snapshot);
            var encrypted = await transit.EncryptAsync(tenant,connection,action,catalogVersion,snapshot,ct);
            if (!encrypted.Success || encrypted.Ciphertext is null)
                return new(false,"ACTION_PROTECTION_UNAVAILABLE",Guid.NewGuid());
            return new(true,"OK",Guid.NewGuid(),new(tenant,connection,connectionVersion,catalogVersion,operationId,action,contact,contactVersion,hash,encrypted.Ciphertext));
        }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
    }

    // Caller owns and commits/rolls back the transaction. A duplicate is a receipt, not authorization to repeat its business mutation.
    internal async Task<DirectActionEnqueueResult> EnqueueAsync(NpgsqlConnection db, NpgsqlTransaction tx, DirectActionIntent intent, CancellationToken ct)
    {
        try
        {
            await using var command = new NpgsqlCommand("SELECT status,action_id FROM platform.enqueue_direct_action($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)",db,tx);
            foreach (var value in new object[] { intent.TenantId, intent.ConnectionId, intent.ConnectionVersion, intent.CatalogVersion,
                intent.OperationId, intent.ActionId, intent.PayloadHash, intent.Ciphertext }) command.Parameters.AddWithValue(value);
            command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)intent.ContactId ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)intent.ContactVersion ?? DBNull.Value });
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return new("unavailable","ACTION_STORAGE_UNAVAILABLE",Guid.NewGuid());
            var status=reader.GetString(0);var id=reader.IsDBNull(1)?(Guid?)null:reader.GetGuid(1);
            if (await reader.ReadAsync(ct)) return new("unavailable","ACTION_STORAGE_UNAVAILABLE",Guid.NewGuid());
            return status switch
            {
                "created" or "duplicate" when id.HasValue => new(status,"OK",Guid.NewGuid(),id),
                "conflict" => new(status,"ACTION_OPERATION_CONFLICT",Guid.NewGuid()),
                "inactive" => new(status,"CONNECTION_INACTIVE",Guid.NewGuid()),
                "contact_stale" => new(status,"CONTACT_VERSION_CONFLICT",Guid.NewGuid()),
                _ => new("unavailable","ACTION_STORAGE_UNAVAILABLE",Guid.NewGuid())
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // PostgreSQL has aborted the caller's transaction; it must be rolled back.
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation && ex.MessageText == "DIRECT_ACTION_GRANT_REQUIRED")
        { return new("inactive","ACTION_GRANT_REQUIRED",Guid.NewGuid()); }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or IOException)
        { return new("unavailable","ACTION_STORAGE_UNAVAILABLE",Guid.NewGuid()); }
    }
}
