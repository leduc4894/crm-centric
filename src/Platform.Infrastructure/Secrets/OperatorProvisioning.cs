using Npgsql;
using static Platform.Infrastructure.Secrets.SecretBindingStore;

namespace Platform.Infrastructure.Secrets;

public sealed class OperatorProvisioning(NpgsqlDataSource database,
    Func<Guid, Guid, SecretDirection, IOperationSecretStore> resolve, byte[] macKey)
{
    private readonly SecretProvisioner provisioner = new(database, resolve, macKey);

    public async Task<ProvisionResult> RunAsync(Guid tenant, Guid installation, Guid operation, byte[] key,
        bool apply, CancellationToken ct, SecretDirection direction = SecretDirection.Inbound)
    {
        var correlation = Guid.NewGuid();
        if (tenant == Guid.Empty || installation == Guid.Empty || operation == Guid.Empty || !Enum.IsDefined(direction) || key.Length == 0 || SecretProvisioner.IsShortInbound(direction, key.Length))
            return new("failed", "PROVISION_INVALID", correlation);
        var mac = provisioner.PayloadMac(tenant, operation, key);
        var committing = false;
        try
        {
            async Task<ProvisionResult> Stage()
            {
                await using var connection = await database.OpenConnectionAsync(ct);
                await using var tx = await connection.BeginTransactionAsync(ct);
                await using var cmd = Command(connection, direction == SecretDirection.Inbound ? "SELECT * FROM platform.operator_provision_intent($1,$2,$3,$4,$5)"
                    : "SELECT * FROM platform.operator_outbound_intent($1,$2,$3,$4,$5)",
                    tenant, installation, operation, mac, correlation);
                SecretReference reference;
                string status;
                await using (var reader = await cmd.ExecuteReaderAsync(ct))
                {
                    if (!await reader.ReadAsync(ct)) return new("failed", "PROVISION_NOT_FOUND", correlation);
                    reference = SecretReference.Restore(reader.GetGuid(0));
                    status = reader.GetString(1);
                }
                committing = true;
                await tx.CommitAsync(CancellationToken.None);
                committing = false;
                return new(status, "OK", correlation, reference);
            }

            var stage = await Stage();
            if (!apply || stage.Reference is not { } reference || stage.State is "active" or "proof_ready") return stage;
            var stored = await provisioner.VerifyStorageAsync(resolve(tenant, installation, direction),
                reference, tenant, direction, operation, mac, key, ct);
            if (stored.State != "active") return new(stored.State, stored.Reason, correlation, reference);
            var current = await Stage();
            if (current.Reference != reference || current.State is "active" or "proof_ready") return current;
            return new(direction == SecretDirection.Inbound ? "PROOF_KEY_CONFIRMATION_REQUIRED" : "OUTBOUND_PROOF_REQUIRED", "OK", correlation, reference);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.CheckViolation &&
            e.MessageText is "PROVISION_SCOPE_CONFLICT" or "CREDENTIAL_INELIGIBLE")
        { return new("failed", e.MessageText, correlation); }
        catch (Exception e) when (e is NpgsqlException or TimeoutException)
        { return new(committing ? "unknown" : "failed", committing ? "PROVISION_COMMIT_UNKNOWN" : "PROVISION_UNAVAILABLE", correlation); }
    }
}
