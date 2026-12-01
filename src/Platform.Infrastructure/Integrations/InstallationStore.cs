using Npgsql;
using Platform.Infrastructure.Identity;

namespace Platform.Infrastructure.Integrations;

public sealed class InstallationStore(NpgsqlDataSource database)
{
    public async Task<string> ApproveAsync(Guid tenantId, Guid installationId, byte[] hash, long revision,
        string[] scopes, string issuer, string subject, Guid correlationId, CancellationToken cancellation)
    {
        await using var connection = await database.OpenConnectionAsync(cancellation);
        await using var transaction = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenantId, cancellation);
        await using var command = new NpgsqlCommand(
            "SELECT platform.approve_snapshot(@tenant,@installation,@hash,@revision,@scopes,@issuer,@subject,@correlation)",
            connection, transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("installation", installationId);
        command.Parameters.AddWithValue("hash", hash);
        command.Parameters.AddWithValue("revision", revision);
        command.Parameters.AddWithValue("scopes", scopes);
        command.Parameters.AddWithValue("issuer", issuer);
        command.Parameters.AddWithValue("subject", subject);
        command.Parameters.AddWithValue("correlation", correlationId);
        var outcome = (string)(await command.ExecuteScalarAsync(cancellation))!;
        await transaction.CommitAsync(cancellation);
        return outcome;
    }
}
