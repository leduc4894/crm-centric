using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Internal only: caller authenticates the approver and must keep the transaction
// open through commit. A consent never grants outbound network permission.
internal static class InstallationEgressConsentStore
{
    internal static async Task<string> StoreAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenant,
        Guid installation, string issuer, string subject, long revision, string manifestHash, string[] origins,
        Guid correlation, CancellationToken ct)
    {
        if (transaction.Connection != connection || transaction.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        await using (var actors = new NpgsqlCommand("SELECT platform.lock_installation_consent_actors(@tenant,@installation,@issuer,@subject)", connection, transaction))
        {
            actors.Parameters.AddWithValue("tenant",tenant); actors.Parameters.AddWithValue("installation",installation);
            actors.Parameters.AddWithValue("issuer",issuer); actors.Parameters.AddWithValue("subject",subject);
            if (await actors.ExecuteScalarAsync(ct) is not true) return "forbidden";
        }
        var trust = await InstallationTrustHeadReader.ReadLockedAsync(connection, transaction, ct);
        FetchResult manifest, sidecar;
        string storedHash, moduleId, version, keyId;
        string[] scopes, requestedOrigins, schemaOrigins;
        await using (var proof = new NpgsqlCommand("SELECT * FROM platform.lock_installation_consent_proof(@tenant,@installation)", connection, transaction))
        {
            proof.Parameters.AddWithValue("tenant",tenant); proof.Parameters.AddWithValue("installation",installation);
            await using var reader = await proof.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return "not_found";
            var source = reader.GetString(0);
            if (!ManifestUrlIdentity.TryCanonicalize(source, out var canonical) || source != canonical)
                throw new InvalidDataException("INSTALL_SNAPSHOT_MISMATCH");
            manifest = new([.. reader.GetFieldValue<byte[]>(1)], new Uri(source, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
            var sibling = reader.GetString(2);
            sidecar = new([.. reader.GetFieldValue<byte[]>(3)], new Uri(sibling, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
            storedHash=reader.GetString(4); moduleId=reader.GetString(5); version=reader.GetString(6);
            scopes=reader.GetFieldValue<string[]>(7); requestedOrigins=reader.GetFieldValue<string[]>(8);
            schemaOrigins=reader.GetFieldValue<string[]>(9); keyId=reader.GetString(10);
        }
        var publisher = PublisherVerifier.Verify(manifest, sidecar, trust, exactSidecar:true);
        var validated = ManifestValidator.Validate(manifest.Bytes.AsMemory(), publisher);
        var projection = InstallationManifestProjection.Create(validated);
        if (publisher.KeyId != keyId || projection.ModuleId != moduleId || projection.Version != version || projection.ManifestHash != storedHash ||
            !projection.RequestedScopes.SequenceEqual(scopes) || !projection.RequestedOrigins.SequenceEqual(requestedOrigins) ||
            !projection.CrossOriginSchemaOrigins.SequenceEqual(schemaOrigins))
            throw new InvalidDataException("INSTALL_SNAPSHOT_MISMATCH");
        await using var command = new NpgsqlCommand("""
            SELECT platform.store_reverified_installation_consent(@tenant,@installation,@issuer,@subject,@revision,@hash,@origins,@correlation,@trust)
            """, connection, transaction);
        command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("installation",installation);
        command.Parameters.AddWithValue("issuer",issuer); command.Parameters.AddWithValue("subject",subject);
        command.Parameters.AddWithValue("revision",revision); command.Parameters.AddWithValue("hash",manifestHash);
        command.Parameters.AddWithValue("origins",origins); command.Parameters.AddWithValue("correlation",correlation);
        command.Parameters.AddWithValue("trust",trust.Revision);
        return (string)(await command.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("INSTALL_STORE_UNAVAILABLE"));
    }
}
