using Npgsql;

namespace Platform.Infrastructure.Integrations;

// Metadata and keyed request fingerprints only. The caller derives the fingerprint with a
// separately protected key; plaintext credential material never enters this store.
public sealed record DirectCredentialOperation(string Status, Guid? OperationId);
public sealed record DirectCredentialOperationDetails(string Status, Guid? OperationId, string? Reason, Guid? Correlation);
public sealed record DirectCredentialSlot(string Slot, long Version, string Status, string? PublicKeyId);
public sealed record DirectCredentialTestBinding(Guid Operation, Guid Request, string ActorIssuer, string ActorSubject, byte[] Fingerprint);

public static class DirectCredentialStore
{
    public static async Task<DirectCredentialTestBinding?> ReadTestAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        Guid tenant, Guid connection, string slot, long version, string issuer, string subject, CancellationToken ct)
    {
        await using var command=new NpgsqlCommand("SELECT operation_id,request_id,actor_issuer,actor_subject,fingerprint FROM platform.read_direct_credential_test($1,$2,$3,$4,$5,$6)",db,tx);
        foreach(object value in new object[]{tenant,connection,slot,version,issuer,subject}) command.Parameters.Add(new NpgsqlParameter { Value=value });
        await using var row=await command.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) ? new(row.GetGuid(0),row.GetGuid(1),row.GetString(2),row.GetString(3),row.GetFieldValue<byte[]>(4)) : null;
    }

    public static async Task<DirectCredentialOperation> ReserveAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        Guid tenant, Guid connection, string slot, Guid idempotencyKey, byte[] fingerprint, long expectedVersion,
        string issuer, string subject, string correlationId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT status,operation_id FROM platform.reserve_direct_credential($1,$2,$3,$4,$5,$6,$7,$8,$9)", db, tx);
        foreach (object value in new object[] { tenant, connection, slot, idempotencyKey, fingerprint, expectedVersion, issuer, subject, correlationId })
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        return await ReadAsync(command, ct);
    }

    public static async Task<DirectCredentialOperation> RevokeAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        Guid tenant, Guid connection, string slot, Guid idempotencyKey, long expectedVersion,
        string issuer, string subject, string correlationId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT status,operation_id FROM platform.revoke_direct_credential($1,$2,$3,$4,$5,$6,$7,$8)", db, tx);
        foreach (object value in new object[] { tenant, connection, slot, idempotencyKey, expectedVersion, issuer, subject, correlationId })
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        return await ReadAsync(command, ct);
    }

    public static async Task<DirectCredentialOperation> PollAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        Guid tenant, Guid connection, Guid operationId, string issuer, string subject, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT status,operation_id FROM platform.poll_direct_credential($1,$2,$3,$4,$5)", db, tx);
        foreach (object value in new object[] { tenant, connection, operationId, issuer, subject })
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        return await ReadAsync(command, ct);
    }

    public static async Task<DirectCredentialOperationDetails> PollDetailsAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        Guid tenant, Guid connection, Guid operationId, string issuer, string subject, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT status,operation_id,reason_token,status_correlation FROM platform.poll_direct_credential_details($1,$2,$3,$4,$5)", db, tx);
        foreach (object value in new object[] { tenant, connection, operationId, issuer, subject })
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Direct credential operation result missing.");
        return new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetGuid(3));
    }

    public static async Task<IReadOnlyList<DirectCredentialSlot>> ListAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        Guid tenant, Guid connection, string issuer, string subject, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT slot,version,status,public_key_id FROM platform.list_direct_credentials($1,$2,$3,$4)", db, tx);
        foreach (object value in new object[] { tenant, connection, issuer, subject })
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<DirectCredentialSlot>();
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return result;
    }

    private static async Task<DirectCredentialOperation> ReadAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Direct credential operation result missing.");
        return new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetGuid(1));
    }
}
