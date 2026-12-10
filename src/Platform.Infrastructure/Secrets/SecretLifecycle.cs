using System.Security.Cryptography;
using Npgsql;
using Platform.Infrastructure.Identity;
using static Platform.Infrastructure.Secrets.SecretBindingStore;

namespace Platform.Infrastructure.Secrets;

public sealed class SecretLifecycle(NpgsqlDataSource database,
    Func<Guid, Guid, SecretDirection, IOperationSecretStore> resolve, SecretProvisioner provisioner)
{
    public Task<ProvisionResult> RotateAsync(string issuer, string subject, Guid tenant, Guid installation,
        SecretReference previous, SecretDirection direction, Guid operation, ReadOnlyMemory<byte> payload, CancellationToken ct) =>
        previous.Id == Guid.Empty || SecretProvisioner.IsShortInbound(direction, payload.Length)
            ? Task.FromResult(new ProvisionResult("failed", "ROTATION_INVALID", Guid.NewGuid()))
            : provisioner.RunAsync(issuer, subject, tenant, installation, direction, operation, payload, ct, previous);

    public Task<ProvisionResult> RevokeAsync(string issuer, string subject, Guid tenant, Guid installation,
        SecretReference reference, CancellationToken ct) => ManageAsync(issuer, subject, tenant, installation, reference, true, ct);

    public Task<ProvisionResult> CleanupEligibilityAsync(string issuer, string subject, Guid tenant, Guid installation,
        SecretReference reference, CancellationToken ct) => ManageAsync(issuer, subject, tenant, installation, reference, false, ct);

    private async Task<ProvisionResult> ManageAsync(string issuer, string subject, Guid tenant, Guid installation,
        SecretReference reference, bool revoke, CancellationToken ct)
    {
        var correlation = Guid.NewGuid();
        if (!ValidManagementScope(issuer, subject, tenant, installation) || reference.Id == Guid.Empty)
            return new("failed", "BINDING_INVALID", correlation);
        try
        {
            await using var connection = await database.OpenConnectionAsync(ct);
            await using var tx = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenant, ct);
            await using var command = Command(connection, "SELECT platform.manage_secret($1,$2,$3,$4,$5,$6,$7)",
                tenant, installation, reference.Id, issuer, subject, revoke, correlation);
            var state = await command.ExecuteScalarAsync(ct) as string;
            if (state is null) return new("failed", "BINDING_NOT_FOUND", correlation);
            await tx.CommitAsync(CancellationToken.None);
            return new(state, state switch
            {
                "held" => "CREDENTIAL_WORK_HELD",
                "revoked" => "CREDENTIAL_REVOKED",
                "ineligible" => "CREDENTIAL_INELIGIBLE",
                _ => "OK"
            }, correlation);
        }
        catch (UnauthorizedAccessException) { return new("failed", "BINDING_NOT_FOUND", correlation); }
        catch (NpgsqlException) { return new("unknown", "BINDING_UNAVAILABLE", correlation); }
    }

    public async Task<SecretResult> ReadAsync(string issuer, string subject, Guid tenant, Guid installation,
        SecretReference reference, CancellationToken ct)
    {
        var correlation = Guid.NewGuid();
        if (!ValidManagementScope(issuer, subject, tenant, installation) || reference.Id == Guid.Empty)
            return new(SecretStatus.Denied, "BINDING_INVALID", correlation);
        try
        {
            async Task<(SecretDirection Direction, Guid Operation, byte[] Mac)?> Eligible()
            {
                await using var connection = await database.OpenConnectionAsync(ct);
                await using var tx = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenant, ct);
                await using var command = Command(connection, "SELECT * FROM platform.eligible_secret($1,$2,$3,$4,$5)",
                    tenant, installation, reference.Id, issuer, subject);
                await using var reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) return null;
                return (reader.GetString(0) == "inbound" ? SecretDirection.Inbound : SecretDirection.Outbound,
                    reader.GetGuid(1), reader.GetFieldValue<byte[]>(2));
            }

            // Release database locks before storage I/O. Reauthorize the bytes against the current binding before return.
            if (await Eligible() is not { } binding) return new(SecretStatus.Denied, "CREDENTIAL_INELIGIBLE", correlation);
            var stored = await resolve(tenant, installation, binding.Direction).ReadAsync(reference, ct);
            if (stored.Status != SecretStatus.Success) return stored;
            if (stored.Version != 1 || stored.OperationId != binding.Operation ||
                !CryptographicOperations.FixedTimeEquals(binding.Mac, provisioner.PayloadMac(tenant, binding.Operation, stored.Value)))
                return new(SecretStatus.OperatorRequired, "CREDENTIAL_RECONCILE", correlation);
            if (SecretProvisioner.IsShortInbound(binding.Direction, stored.Value.Length))
                return new(SecretStatus.Denied, "CREDENTIAL_KEY_TOO_SHORT", correlation);
            var current = await Eligible();
            return current is { } live && live.Direction == binding.Direction && live.Operation == binding.Operation
                && CryptographicOperations.FixedTimeEquals(live.Mac, binding.Mac)
                ? stored : new(SecretStatus.Denied, "CREDENTIAL_INELIGIBLE", correlation);
        }
        catch (UnauthorizedAccessException) { return new(SecretStatus.Denied, "BINDING_NOT_FOUND", correlation); }
        catch (NpgsqlException) { return new(SecretStatus.Unavailable, "BINDING_UNAVAILABLE", correlation); }
    }
}
