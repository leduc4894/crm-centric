using System.Data;
using Npgsql;
using Platform.Infrastructure.Identity;

namespace Platform.Infrastructure.Integration;

public sealed record InstallationReceipt(Guid InstallationId, Guid CorrelationId);

// Internal storage boundary only. The caller must supply the exact canonical v1
// URL from a validated request; this class is not an HTTP acceptance endpoint.
public static class InstallationStore
{
    public static async Task<InstallationReceipt> CreateAsync(NpgsqlConnection connection, Guid tenantId, string issuer,
        string subject, Guid idempotencyKey, string canonicalManifestUrl, Guid correlationId, CancellationToken ct)
    {
        await using var transaction = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenantId, ct, IsolationLevel.ReadCommitted);
        InstallationReceipt receipt;
        try
        {
            await using var command = new NpgsqlCommand("SELECT receipt_id, receipt_correlation, outcome FROM platform.accept_installation(@tenant,@issuer,@subject,@key,@url,@correlation)", connection, transaction);
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("issuer", issuer);
            command.Parameters.AddWithValue("subject", subject);
            command.Parameters.AddWithValue("key", idempotencyKey);
            command.Parameters.AddWithValue("url", canonicalManifestUrl);
            command.Parameters.AddWithValue("correlation", correlationId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("INSTALL_STORE_UNAVAILABLE");
            receipt = new(reader.GetGuid(0), reader.GetGuid(1));
            if (reader.GetString(2) != "accepted") throw new InvalidOperationException("INSTALL_IDEMPOTENCY_CONFLICT");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            throw new UnauthorizedAccessException("TENANT_ACCESS_DENIED", ex);
        }
        try
        {
            await transaction.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("INSTALL_COMMIT_UNKNOWN", ex);
        }
        return receipt;
    }
}
