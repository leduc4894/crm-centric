using Npgsql;
using Platform.Infrastructure.Identity;

namespace Platform.Infrastructure.Integrations;

internal sealed record StageResult(string Reason, Guid CorrelationId);

public sealed class InstallationStore(NpgsqlDataSource database)
{
    internal async Task<StageResult> StageAsync(Guid tenantId, Guid installationId, Uri source, ManifestVerifier verifier,
        EndpointPolicy policy, string issuer, string subject, Guid correlationId, CancellationToken cancellation)
    {
        try
        {
            var outcome = await StageCoreAsync(tenantId, installationId, source, verifier, policy, issuer, subject,
                correlationId, cancellation);
            return new(outcome, correlationId);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return new("INSTALLATION_TIMEOUT", correlationId);
        }
        catch (UnauthorizedAccessException) { return new("INSTALLATION_FORBIDDEN", correlationId); }
        catch (NpgsqlException) { return new("INSTALLATION_STORAGE_FAILED", correlationId); }
        catch (System.Text.Json.JsonException) { return new("MANIFEST_SHAPE_INVALID", correlationId); }
        catch (InvalidDataException error)
        {
            return new(error.Message switch
            {
                "ENDPOINT_ORIGIN_DENIED" => "INSTALLATION_ORIGIN_DENIED",
                "MANIFEST_SIGNATURE_INVALID" or "MANIFEST_SHAPE_INVALID" or "MANIFEST_DESCRIPTOR_DUPLICATE" or
                "MANIFEST_NAMESPACE_INVALID" or "MANIFEST_SCOPE_INVALID" or
                "SCHEMA_HASH_INVALID" or "SCHEMA_INVALID" or "SCHEMA_DEPTH_INVALID" or "SCHEMA_REFERENCE_INVALID" or
                "SCHEMA_DIALECT_INVALID" or "PANEL_SCHEMA_UNSUPPORTED" => error.Message,
                _ => "INSTALLATION_VALIDATION_FAILED"
            }, correlationId);
        }
        catch (HttpRequestException error)
        {
            for (Exception? cause = error; cause != null; cause = cause.InnerException)
            {
                if (cause.Message == "ENDPOINT_ORIGIN_DENIED") return new("INSTALLATION_ORIGIN_DENIED", correlationId);
                if (cause.Message is "MANIFEST_URL_INVALID" or "ENDPOINT_ADDRESS_DENIED" or
                    "ENDPOINT_RESPONSE_TOO_LARGE" or "ENDPOINT_REDIRECT_LIMIT" or "INSTALLATION_REDIRECT_DENIED" or "INSTALLATION_TLS_CERTIFICATE_INVALID") return new(cause.Message, correlationId);
            }
            return new("INSTALLATION_FETCH_FAILED", correlationId);
        }
        catch (IOException) { return new("INSTALLATION_FETCH_FAILED", correlationId); }
        catch (System.Net.Sockets.SocketException) { return new("INSTALLATION_FETCH_FAILED", correlationId); }
        catch (System.Security.Authentication.AuthenticationException) { return new("INSTALLATION_FETCH_FAILED", correlationId); }
        catch (TimeoutException) { return new("INSTALLATION_TIMEOUT", correlationId); }
    }

    private async Task<string> StageCoreAsync(Guid tenantId, Guid installationId, Uri source, ManifestVerifier verifier,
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
        return await StageVerifiedAsync(tenantId, installationId, fetched.Bytes, fetched.Schemas, fetched.Proof, issuer, subject,
            correlationId, cancellation);
    }

    internal async Task<string> StageVerifiedAsync(Guid tenantId, Guid installationId, byte[] manifest,
        IReadOnlyList<PinnedSchema> schemas, ManifestProof proof, string issuer, string subject, Guid correlationId, CancellationToken cancellation)
    {
        var bundle = System.Text.Json.JsonSerializer.Serialize(schemas);
        await using var connection = await database.OpenConnectionAsync(cancellation);
        await using var transaction = await VerifiedTenantTransaction.BeginAsync(connection, issuer, subject, tenantId, cancellation);
        await using var command = new NpgsqlCommand(
            "SELECT platform.stage_verified_release(@tenant,@installation,@manifest,@bundle,@module,@key,@fingerprint,@source,@sidecar,@issuer,@subject,@correlation)",
            connection, transaction);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("installation", installationId);
        command.Parameters.AddWithValue("manifest", manifest);
        command.Parameters.AddWithValue("module", proof.ModuleId);
        command.Parameters.AddWithValue("key", proof.KeyId);
        command.Parameters.AddWithValue("fingerprint", Convert.FromHexString(proof.KeyFingerprint));
        command.Parameters.AddWithValue("source", proof.Source.AbsoluteUri);
        command.Parameters.AddWithValue("sidecar", proof.Sidecar);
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
