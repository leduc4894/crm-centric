using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;
using Platform.Infrastructure.Identity;
using static Platform.Infrastructure.Secrets.SecretBindingStore;

namespace Platform.Infrastructure.Secrets;

public sealed record ProvisionResult(string State, string Reason, Guid CorrelationId, SecretReference? Reference = null);

public sealed class SecretProvisioner
{
    internal static bool IsShortInbound(SecretDirection direction, int length) =>
        direction == SecretDirection.Inbound && length < 32;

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

    internal byte[] PayloadMac(Guid tenant, Guid operation, ReadOnlyMemory<byte> payload)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, macKey);
        hmac.AppendData(tenant.ToByteArray());
        hmac.AppendData(operation.ToByteArray());
        hmac.AppendData(payload.Span);
        return hmac.GetHashAndReset();
    }

    internal async Task<ProvisionResult> RunAsync(string issuer, string subject, Guid tenant, Guid installation,
        SecretDirection direction, Guid operationId, ReadOnlyMemory<byte>? payload, CancellationToken ct, SecretReference? predecessor = null)
    {
        var correlation = Guid.NewGuid();
        if (!ValidManagementScope(issuer, subject, tenant, installation) || !Enum.IsDefined(direction)
            || operationId == Guid.Empty || payload is { IsEmpty: true }
            || (payload is {} bytes && IsShortInbound(direction, bytes.Length)))
            return new("failed", "PROVISION_INVALID", correlation);

        var fence = Guid.NewGuid();
        SecretReference reference;
        byte[] expected;
        var confirmedState = "failed";
        var awaitingCommit = false;
        try
        {
            var mac = payload.HasValue ? PayloadMac(tenant, operationId, payload.Value) : null;
            await using (var connection = await database.OpenConnectionAsync(ct))
            {
                await using var tx = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenant, ct);
                var directionName = direction == SecretDirection.Inbound ? "inbound" : "outbound";
                await using var intent = Command(connection,
                    predecessor.HasValue ? "SELECT * FROM platform.rotation_intent($1,$2,$3,$4,$5,$6,$7,$8,$9)"
                        : "SELECT * FROM platform.secret_intent($1,$2,$3,$4,$5,$6,$7,$8)",
                    tenant, installation, directionName, operationId, (object?)mac ?? DBNull.Value, issuer, subject, correlation);
                if (predecessor is {} prior) intent.Parameters.Add(new NpgsqlParameter { Value = prior.Id });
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
                if (state == "active")
                {
                    await using var current = Command(connection, "SELECT status FROM platform.read_secret_binding($1,$2,$3,$4,$5)",
                        tenant, installation, reference.Id, issuer, subject);
                    state = await current.ExecuteScalarAsync(ct) as string ?? "missing";
                    if (state == "active") return new(state, "OK", correlation, reference);
                    if (state == "ineligible") return new(state, "CREDENTIAL_INELIGIBLE", correlation);
                    if (state == "expired") return new(state, "CREDENTIAL_EXPIRED", correlation);
                    if (state == "missing") return new("failed", "PROVISION_NOT_FOUND", correlation);
                }
                if (state == "proof_ready") return new(state, "OK", correlation, reference);
                if (state == "quarantined") return new(state, "CREDENTIAL_OPERATOR_REQUIRED", correlation);
                if (state == "revoked") return new(state, "PROVISION_REVOKED", correlation);
                await using var claim = Command(connection, "SELECT platform.claim_secret_intent($1,$2,$3,$4,$5,$6)",
                    tenant, installation, reference.Id, issuer, subject, fence);
                if (await claim.ExecuteScalarAsync(ct) is not true) return new(state, "PROVISION_BUSY", correlation, reference);
                await CommitAsync(tx, state);
            }

            var store = resolve(tenant, installation, direction);
            var outcome = await VerifyStorageAsync(store, reference, tenant, direction, operationId, expected, payload, ct);
            return await Finish(outcome.State, outcome.Reason);

            async Task<ProvisionResult> Finish(string state, string reason)
            {
                await using var connection = await database.OpenConnectionAsync(ct);
                await using var tx = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenant, ct);
                await using var guard = Command(connection, "SELECT platform.quarantine_lost_predecessor($1,$2,$3,$4,$5,$6,$7)",
                    tenant, installation, reference.Id, issuer, subject, fence, correlation);
                if (await guard.ExecuteScalarAsync(ct) is true)
                {
                    await CommitAsync(tx, "quarantined");
                    return new("quarantined", "ROTATION_PREDECESSOR_LOST", correlation);
                }
                if (state == "active")
                {
                    await using var disposition = Command(connection, "SELECT platform.proof_key_flow($1,$2,$3,$4,$5)",
                        tenant, installation, reference.Id, issuer, subject);
                    var flow = await disposition.ExecuteScalarAsync(ct) as string;
                    if (flow != "LEGACY")
                    {
                        state = "pending";
                        reason = flow == "PROOF_KEY_CONFIRMATION_REQUIRED" ? flow : "PROOF_KEY_FLOW_DEFERRED";
                    }
                }
                await using var finish = Command(connection, "SELECT platform.finish_secret_intent($1,$2,$3,$4,$5,$6,$7,$8)",
                    tenant, installation, reference.Id, issuer, subject, fence, state, correlation);
                if (await finish.ExecuteScalarAsync(ct) is not true) return new("pending", "PROVISION_LEASE_LOST", correlation);
                await CommitAsync(tx, state);
                return new(state, reason, correlation, reference);
            }
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.CheckViolation && error.MessageText == "CREDENTIAL_INELIGIBLE")
        { return new("ineligible", "CREDENTIAL_INELIGIBLE", correlation); }
        catch (UnauthorizedAccessException) { return new("failed", "PROVISION_NOT_FOUND", correlation); }
        catch (PostgresException e) when (confirmedState == "failed" && e.SqlState == PostgresErrorCodes.UniqueViolation)
        { return new("conflict", "PROVISION_CONFLICT", correlation); }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            // Server-reported integrity and serialization failures definitively abort COMMIT.
            var rejected = ex is PostgresException pg &&
                (pg.SqlState.StartsWith("23", StringComparison.Ordinal) ||
                 pg.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected);
            if (awaitingCommit && !rejected) return new("unknown", "PROVISION_COMMIT_UNKNOWN", correlation);
            return new(confirmedState, "PROVISION_UNAVAILABLE", correlation);
        }

        async Task CommitAsync(NpgsqlTransaction tx, string state)
        {
            ct.ThrowIfCancellationRequested();
            awaitingCommit = true;
            // Once COMMIT is sent, wait for its acknowledgment even if the caller disconnects.
            await tx.CommitAsync(CancellationToken.None);
            confirmedState = state;
            awaitingCommit = false;
        }
    }

    internal async Task<(string State, string Reason)> VerifyStorageAsync(IOperationSecretStore store,
        SecretReference reference, Guid tenant, SecretDirection direction, Guid operation, byte[] expected, ReadOnlyMemory<byte>? payload,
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
            if (IsShortInbound(direction, read.Value.Length)) return ("reconcile", "CREDENTIAL_KEY_TOO_SHORT");
            return ("active", "OK");
        }
        catch (HttpRequestException) { return ("reconcile", "PROVISION_WRITE_UNKNOWN"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return ("reconcile", "PROVISION_WRITE_UNKNOWN"); }
    }

}
