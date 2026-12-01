using System.Text;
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
        RunAsync<TenantSecretBinding>(
            ValidManagementScope(issuer, subject, tenant, installation) && Enum.IsDefined(direction) && ValidKey(keyId),
            async (connection, correlation) =>
        {
            await using var tx = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenant, ct);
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
        RunAsync<TenantSecretBinding>(ValidManagementScope(issuer, subject, tenant, installation) && reference.Id != Guid.Empty,
            async (connection, _) =>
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
        RunAsync<InboundBinding>(installation != Guid.Empty && ValidKey(keyId), async (connection, _) =>
        {
            await using var command = Command(connection, "SELECT * FROM platform.inbound_binding($1,$2)", installation, keyId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            return new(reader.GetGuid(0), SecretReference.Restore(reader.GetGuid(1)), reader.GetString(2));
        }, ct, absentReason: "WEBHOOK_AUTH_INVALID", invalidReason: "WEBHOOK_AUTH_INVALID");

    private static bool ValidKey(string? value) => value is { Length: >= 1 and <= 64 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static bool ValidManagementScope(string? issuer, string? subject, Guid tenant, Guid installation) =>
        tenant != Guid.Empty && installation != Guid.Empty && ValidIdentityPart(issuer, 2048) && ValidIdentityPart(subject, 256);

    private static bool ValidIdentityPart(string? value, int maxCharacters)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2 * maxCharacters) return false;
        var characters = 0;
        for (var offset = 0; offset < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, offset, out var rune) || rune.Value == 0 || ++characters > maxCharacters)
                return false;
            offset += rune.Utf16SequenceLength;
        }
        return true;
    }

    private async Task<BindingResult<T>> RunAsync<T>(bool validArguments, Func<NpgsqlConnection, Guid, Task<T?>> operation,
        CancellationToken ct, string absentReason = "BINDING_NOT_FOUND", string invalidReason = "BINDING_INVALID") where T : class
    {
        var correlation = Guid.NewGuid();
        if (!validArguments) return new(null, invalidReason, correlation);
        try
        {
            await using var connection = await database.OpenConnectionAsync(ct);
            var binding = await operation(connection, correlation);
            return new(binding, binding is null ? absentReason : "OK", correlation);
        }
        catch (UnauthorizedAccessException) { return new(null, absentReason, correlation); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        { return new(null, "BINDING_CONFLICT", correlation); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation && ex.MessageText == "CREDENTIAL_INELIGIBLE")
        { return new(null, "CREDENTIAL_INELIGIBLE", correlation); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        { return new(null, "BINDING_INVALID", correlation); }
        catch (NpgsqlException) { return new(null, "BINDING_UNAVAILABLE", correlation); }
    }

    internal static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return command;
    }
}
