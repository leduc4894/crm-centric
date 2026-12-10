using System.Security.Cryptography;
using Npgsql;
using Platform.Infrastructure.Integrations;
using static Platform.Infrastructure.Integrations.ChallengeDatabase;

namespace Platform.Infrastructure.Secrets;

public sealed class OutboundProofVerifier(NpgsqlDataSource database, EndpointPolicy endpoints,
    Func<Guid, Guid, SecretDirection, IOperationSecretStore> resolve, byte[] macKey)
{
    private sealed record Reservation(Guid Fence, Guid Reference, byte[] Mac, OutboundProofAttempt Attempt);
    private readonly SecretProvisioner ownership = new(database, resolve, macKey);
    private readonly ChallengeDatabase transactions = new(database);
    private readonly OutboundCredentialProbe probe = new(endpoints);

    public async Task<ProvisionResult> VerifyAsync(Guid tenant, Guid installation, Guid operation, CancellationToken ct)
    {
        var correlation = Guid.NewGuid();
        if (tenant == Guid.Empty || installation == Guid.Empty || operation == Guid.Empty)
            return new("failed", "PROVISION_INVALID", correlation);
        try
        {
            var recorded = await Result();
            if (recorded != null) return recorded;
            var reservation = await transactions.InTenantAsync<Reservation?>(tenant, async (conn, tx) =>
            {
                await using var command = Query(conn, tx, "SELECT * FROM platform.outbound_proof_attempt($1,$2,$3,$4)",
                    tenant, installation, operation, correlation);
                await using var reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) return null;
                var request = new OutboundProofAttempt(tenant, installation, operation, reader.GetInt64(5), reader.GetString(6),
                    reader.GetString(7), reader.GetString(8), reader.GetString(9), reader.GetFieldValue<string[]>(10),
                    new Uri(reader.GetString(11)), reader.GetFieldValue<byte[]>(12),
                    Convert.ToHexStringLower(reader.GetFieldValue<byte[]>(1)), reader.GetInt64(2));
                return new(reader.GetGuid(0), reader.GetGuid(3), reader.GetFieldValue<byte[]>(4), request);
            }, ct);
            if (reservation == null) return await Result() ?? new("pending", "OUTBOUND_ATTEMPT_UNAVAILABLE", correlation);
            var store = resolve(tenant, installation, SecretDirection.Outbound);
            var value = await store.ReadAsync(SecretReference.Restore(reservation.Reference), ct);
            if (value.Status != SecretStatus.Success || value.Version != 1 || value.OperationId != operation
                || !CryptographicOperations.FixedTimeEquals(ownership.PayloadMac(tenant, operation, value.Value), reservation.Mac))
                return new("pending", "OUTBOUND_STORAGE_UNCONFIRMED", correlation);
            var evidence = await probe.VerifyAsync(reservation.Attempt, value.Value, ct, (exp, deadline) =>
                transactions.InTenantAsync(tenant, async (conn, tx) =>
                {
                    await using var cmd = Query(conn,tx,"SELECT platform.record_outbound_token_expiry($1,$2,$3,$4,$5)",
                        tenant,installation,operation,reservation.Fence,exp);
                    return await cmd.ExecuteScalarAsync(deadline) is true;
                }, deadline));
            if (evidence.ReceiptDigest == null) return new("pending", evidence.Reason, correlation);
            var reason = await transactions.InTenantAsync(tenant, async (conn, tx) =>
            {
                await using var command = Query(conn, tx, "SELECT platform.finish_outbound_proof($1,$2,$3,$4,$5,$6)",
                    tenant, installation, operation, reservation.Fence, evidence.ReceiptDigest, correlation);
                return (string)(await command.ExecuteScalarAsync(ct))!;
            }, ct);
            return new(reason is "OUTBOUND_CREDENTIAL_ACTIVATED" or "OUTBOUND_ACTIVATION_RECORDED" ? "active" : "pending",
                reason, correlation);
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or HttpRequestException or IOException)
        {
            try { return await Result() ?? new("unknown", "OUTBOUND_PROOF_OUTCOME_UNKNOWN", correlation); }
            catch (Exception lookup) when (lookup is NpgsqlException or TimeoutException)
            { return new("unknown", "OUTBOUND_PROOF_OUTCOME_UNKNOWN", correlation); }
        }

        async Task<ProvisionResult?> Result()
        {
            var result = await transactions.InTenantAsync(tenant, async (conn, tx) =>
            {
                await using var command = Query(conn, tx, "SELECT platform.outbound_proof_result($1,$2,$3)", tenant, installation, operation);
                return await command.ExecuteScalarAsync(ct) as string;
            }, ct);
            return result == null ? null : new(result == "OUTBOUND_ACTIVATION_RECORDED" ? "active" : "ineligible", result, correlation);
        }
    }
}
