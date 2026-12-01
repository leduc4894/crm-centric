using System.Security.Cryptography;
using Npgsql;

namespace Platform.Infrastructure.Secrets;

// Used by a separate operator process. Inputs identify the exact out-of-band provisioned key.
public sealed class PendingProofKeyVerifier(NpgsqlDataSource database,
    Func<Guid, Guid, SecretDirection, IOperationSecretStore> resolve, byte[] macKey)
{
    private readonly SecretProvisioner provisioner = new(database, resolve, macKey);

    public async Task<ProvisionResult> ConfirmAsync(Guid tenant, Guid installation, Guid referenceId,
        Guid operation, ReadOnlyMemory<byte> operatorKey, CancellationToken ct)
    {
        var correlation = Guid.NewGuid();
        if (tenant == Guid.Empty || installation == Guid.Empty || referenceId == Guid.Empty ||
            operation == Guid.Empty || operatorKey.Length < 32)
            return new("failed", "PROOF_KEY_INVALID", correlation);
        var reference = SecretReference.Restore(referenceId);
        try
        {
            var stored = await resolve(tenant, installation, SecretDirection.Inbound).ReadAsync(reference, ct);
            if (stored.Status != SecretStatus.Success) return new("failed", stored.Reason, correlation);
            if (stored.OperationId != operation || stored.Version != 1 ||
                !CryptographicOperations.FixedTimeEquals(operatorKey.Span, stored.Value.Span))
                return new("failed", "PROVISION_OWNERSHIP_CONFLICT", correlation);
            var mac = provisioner.PayloadMac(tenant, operation, stored.Value);
            await using var connection = await database.OpenConnectionAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(ct);
            await using var selector = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", connection, tx);
            selector.Parameters.AddWithValue(tenant.ToString("D"));
            await selector.ExecuteScalarAsync(ct);
            await using var command = new NpgsqlCommand("SELECT platform.confirm_pending_proof_key($1,$2,$3,$4,$5,$6)", connection, tx);
            foreach (var value in new object[] { tenant, installation, reference.Id, operation, mac, correlation })
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            if (await command.ExecuteScalarAsync(ct) is not true)
                return new("failed", "PROOF_KEY_INELIGIBLE", correlation);
            await tx.CommitAsync(CancellationToken.None);
            return new("proof_ready", "OK", correlation, reference);
        }
        catch (Exception error) when (error is NpgsqlException or HttpRequestException or TimeoutException)
        {
            return new("unknown", "PROOF_KEY_UNAVAILABLE", correlation);
        }
    }
}
