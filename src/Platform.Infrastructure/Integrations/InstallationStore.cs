using Npgsql;
using Platform.Infrastructure.Identity;

namespace Platform.Infrastructure.Integrations;

public sealed class InstallationStore(NpgsqlDataSource database)
{
    internal async Task<string> StageAsync(Guid tenantId, Guid installationId, Uri source, ManifestVerifier verifier,
        EndpointPolicy policy, string issuer, string subject, Guid correlationId, CancellationToken cancellation)
    {
        await using (var connection = await database.OpenConnectionAsync(cancellation))
        await using (var transaction = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenantId, cancellation))
        {
            await using var check = new NpgsqlCommand("SELECT platform.can_stage_manifest($1,$2,$3,$4)", connection, transaction);
            check.Parameters.Add(new NpgsqlParameter { Value = tenantId });
            check.Parameters.Add(new NpgsqlParameter { Value = installationId });
            check.Parameters.Add(new NpgsqlParameter { Value = issuer });
            check.Parameters.Add(new NpgsqlParameter { Value = subject });
            if (await check.ExecuteScalarAsync(cancellation) is not true) return "INSTALLATION_FORBIDDEN";
            await transaction.CommitAsync(cancellation);
        }
        var fetched = await verifier.FetchVerifiedAsync(source, policy, cancellation);
        return await StageVerifiedAsync(tenantId, installationId, fetched.Bytes, fetched.Schemas, issuer, subject,
            correlationId, cancellation);
    }

    internal async Task<string> StageVerifiedAsync(Guid tenantId, Guid installationId, byte[] manifest,
        IReadOnlyList<PinnedSchema> schemas, string issuer, string subject, Guid correlationId, CancellationToken cancellation)
    {
        var bundle = System.Text.Json.JsonSerializer.Serialize(schemas);
        await using var connection = await database.OpenConnectionAsync(cancellation);
        await using var transaction = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenantId, cancellation);
        await using var command = new NpgsqlCommand(
            "SELECT platform.stage_manifest_release(@tenant,@installation,@manifest,@bundle,@issuer,@subject,@correlation)",
            connection, transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("installation", installationId);
        command.Parameters.AddWithValue("manifest", manifest);
        command.Parameters.AddWithValue("bundle", NpgsqlTypes.NpgsqlDbType.Jsonb, bundle);
        command.Parameters.AddWithValue("issuer", issuer);
        command.Parameters.AddWithValue("subject", subject);
        command.Parameters.AddWithValue("correlation", correlationId);
        var outcome = (string)(await command.ExecuteScalarAsync(cancellation))!;
        await transaction.CommitAsync(cancellation);
        return outcome;
    }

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
