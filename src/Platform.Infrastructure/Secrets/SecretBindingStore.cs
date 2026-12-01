using Npgsql;
using Platform.Infrastructure.Identity;

namespace Platform.Infrastructure.Secrets;

public sealed record BindingResult<T>(T? Binding, string Reason, Guid CorrelationId) where T : class;
public sealed record TenantSecretBinding(SecretReference Reference, SecretDirection Direction, string KeyId, string Status);
public sealed record InboundBinding(Guid TenantId, SecretReference Reference, string Status);

public sealed class SecretBindingStore(NpgsqlDataSource database)
{
    public Task<BindingResult<TenantSecretBinding>> CreateAsync(string issuer, string subject, Guid tenant,
        Guid installation, SecretDirection direction, string keyId, CancellationToken ct) =>
        RunAsync<TenantSecretBinding>(async (connection, correlation) =>
        {
            await using var tx = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenant, ct);
            if (!Enum.IsDefined(direction)) return null;
            var directionName = direction == SecretDirection.Inbound ? "inbound" : "outbound";
            await using var command = Command(connection,
                "SELECT platform.create_secret_binding($1,$2,$3,$4,$5,$6,$7)",
                tenant, installation, directionName, keyId, issuer, subject, correlation);
            if (await command.ExecuteScalarAsync(ct) is not Guid reference) return null;
            await tx.CommitAsync(ct);
            return new(SecretReference.Restore(reference), direction, keyId, "pending");
        }, ct);

    public Task<BindingResult<TenantSecretBinding>> ReadAsync(string issuer, string subject, Guid tenant,
        Guid installation, SecretReference reference, CancellationToken ct) =>
        RunAsync<TenantSecretBinding>(async (connection, _) =>
        {
            await using var tx = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenant, ct);
            await using var command = Command(connection,
                "SELECT * FROM platform.read_secret_binding($1,$2,$3,$4,$5)", tenant, installation, reference.Id, issuer, subject);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            return new(reference, reader.GetString(1) == "inbound" ? SecretDirection.Inbound : SecretDirection.Outbound,
                reader.GetString(2), reader.GetString(3));
        }, ct);

    public Task<BindingResult<InboundBinding>> LookupInboundAsync(Guid installation, string keyId, CancellationToken ct) =>
        RunAsync<InboundBinding>(async (connection, _) =>
        {
            await using var command = Command(connection, "SELECT * FROM platform.inbound_binding($1,$2)", installation, keyId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            return new(reader.GetGuid(0), SecretReference.Restore(reader.GetGuid(1)), reader.GetString(2));
        }, ct, "WEBHOOK_AUTH_INVALID");

    private async Task<BindingResult<T>> RunAsync<T>(Func<NpgsqlConnection, Guid, Task<T?>> operation,
        CancellationToken ct, string absentReason = "BINDING_NOT_FOUND") where T : class
    {
        var correlation = Guid.NewGuid();
        try
        {
            await using var connection = await database.OpenConnectionAsync(ct);
            var binding = await operation(connection, correlation);
            return new(binding, binding is null ? absentReason : "OK", correlation);
        }
        catch (UnauthorizedAccessException) { return new(null, absentReason, correlation); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        { return new(null, "BINDING_CONFLICT", correlation); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        { return new(null, "BINDING_INVALID", correlation); }
        catch (NpgsqlException) { return new(null, "BINDING_UNAVAILABLE", correlation); }
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return command;
    }
}
