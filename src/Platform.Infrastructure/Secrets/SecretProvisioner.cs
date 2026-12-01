using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;
using Platform.Infrastructure.Identity;
using static Platform.Infrastructure.Secrets.SecretBindingStore;

namespace Platform.Infrastructure.Secrets;

public sealed record ProvisionResult(string State, string Reason, Guid CorrelationId, SecretReference? Reference = null);

public sealed class SecretProvisioner
{
    private readonly NpgsqlDataSource database;
    private readonly Func<Guid, Guid, SecretDirection, IOperationSecretStore> resolve;
    private readonly byte[] macKey;

    // All workers use the same high-entropy key supplied from protected workload configuration.
    public SecretProvisioner(NpgsqlDataSource database, Func<Guid, Guid, SecretDirection, IOperationSecretStore> resolve,
        ReadOnlySpan<byte> macKey)
    {
        if (macKey.Length < 32) throw new ArgumentException("Provisioning requires a 256-bit MAC key.");
        this.database = database;
        this.resolve = resolve;
        this.macKey = macKey.ToArray();
    }

    public Task<ProvisionResult> ProvisionAsync(string issuer, string subject, Guid tenant, Guid installation,
        SecretDirection direction, Guid operationId, ReadOnlyMemory<byte> secret, CancellationToken ct) =>
        RunAsync(issuer, subject, tenant, installation, direction, operationId, secret, ct);

    private byte[] PayloadMac(Guid tenant, Guid operation, ReadOnlyMemory<byte> payload)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, macKey);
        hmac.AppendData(tenant.ToByteArray());
        hmac.AppendData(operation.ToByteArray());
        hmac.AppendData(payload.Span);
        return hmac.GetHashAndReset();
    }

    internal async Task<ProvisionResult> RunAsync(string issuer, string subject, Guid tenant, Guid installation,
        SecretDirection direction, Guid operationId, ReadOnlyMemory<byte>? payload, CancellationToken ct)
    {
        var correlation = Guid.NewGuid();
        if (!ValidManagementScope(issuer, subject, tenant, installation) || !Enum.IsDefined(direction)
            || operationId == Guid.Empty || payload is { IsEmpty: true })
            return new("failed", "PROVISION_INVALID", correlation);

        var fence = Guid.NewGuid();
        SecretReference reference;
        byte[] expected;
        try
        {
            var mac = payload.HasValue ? PayloadMac(tenant, operationId, payload.Value) : null;
            await using (var connection = await database.OpenConnectionAsync(ct))
            {
                await using var tx = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenant, ct);
                var directionName = direction == SecretDirection.Inbound ? "inbound" : "outbound";
                await using var intent = Command(connection,
                    "SELECT * FROM platform.secret_intent($1,$2,$3,$4,$5,$6,$7,$8)",
                    tenant, installation, directionName, operationId, (object?)mac ?? DBNull.Value, issuer, subject, correlation);
                intent.Parameters[4].NpgsqlDbType = NpgsqlDbType.Bytea;
                string state;
                await using (var reader = await intent.ExecuteReaderAsync(ct))
                {
                    if (!await reader.ReadAsync(ct)) return new("failed", "PROVISION_NOT_FOUND", correlation);
                    reference = SecretReference.Restore(reader.GetGuid(0));
                    state = reader.GetString(1);
                    expected = reader.GetFieldValue<byte[]>(2);
                }
                if (mac != null && !CryptographicOperations.FixedTimeEquals(mac, expected))
                    return new("conflict", "PROVISION_PAYLOAD_CONFLICT", correlation);
                if (state == "active") return new(state, "OK", correlation, reference);
                if (state == "revoked") return new(state, "PROVISION_REVOKED", correlation);
                await using var claim = Command(connection, "SELECT platform.claim_secret_intent($1,$2,$3,$4,$5,$6)",
                    tenant, installation, reference.Id, issuer, subject, fence);
                if (await claim.ExecuteScalarAsync(ct) is not true) return new(state, "PROVISION_BUSY", correlation, reference);
                await tx.CommitAsync(ct);
            }

            var store = resolve(tenant, installation, direction);
            var outcome = await VerifyStorageAsync(store, reference, tenant, operationId, expected, payload, ct);
            return await Finish(outcome.State, outcome.Reason);

            async Task<ProvisionResult> Finish(string state, string reason)
            {
                await using var connection = await database.OpenConnectionAsync(ct);
                await using var tx = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenant, ct);
                await using var finish = Command(connection, "SELECT platform.finish_secret_intent($1,$2,$3,$4,$5,$6,$7,$8)",
                    tenant, installation, reference.Id, issuer, subject, fence, state, correlation);
                if (await finish.ExecuteScalarAsync(ct) is not true) return new("pending", "PROVISION_LEASE_LOST", correlation);
                await tx.CommitAsync(ct);
                return new(state, reason, correlation, reference);
            }
        }
        catch (UnauthorizedAccessException) { return new("failed", "PROVISION_NOT_FOUND", correlation); }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        { return new("conflict", "PROVISION_CONFLICT", correlation); }
        catch (NpgsqlException) { return new("pending", "PROVISION_UNAVAILABLE", correlation); }
    }

    private async Task<(string State, string Reason)> VerifyStorageAsync(IOperationSecretStore store,
        SecretReference reference, Guid tenant, Guid operation, byte[] expected, ReadOnlyMemory<byte>? payload,
        CancellationToken ct)
    {
        try
        {
            var read = await store.ReadAsync(reference, ct);
            if (read.Status == SecretStatus.NotFound)
            {
                if (!payload.HasValue) return ("pending", "PROVISION_AWAITING_PAYLOAD");
                var write = await store.CreateOwnedAsync(reference, operation, payload.Value, ct);
                if (write.Status != SecretStatus.Success) return ("reconcile", write.Reason);
                read = await store.ReadAsync(reference, ct);
            }
            if (read.Status != SecretStatus.Success) return ("reconcile", read.Reason);
            if (read.OperationId != operation || read.Version != 1 ||
                !CryptographicOperations.FixedTimeEquals(PayloadMac(tenant, operation, read.Value), expected))
                return ("reconcile", "PROVISION_OWNERSHIP_CONFLICT");
            return ("active", "OK");
        }
        catch (HttpRequestException) { return ("reconcile", "PROVISION_WRITE_UNKNOWN"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return ("reconcile", "PROVISION_WRITE_UNKNOWN"); }
    }

}
