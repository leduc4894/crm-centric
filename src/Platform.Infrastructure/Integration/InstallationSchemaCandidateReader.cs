using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Internal proof reader only: a returned candidate does not authorize a fetch.
// The caller must retain the transaction until its guarded database effect.
internal static class InstallationSchemaCandidateReader
{
    internal static async Task<ValidatedManifest?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid tenant, Guid work, long token, CancellationToken ct)
    {
        if (transaction.Connection != connection || transaction.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        FetchResult manifest, sidecar;
        string hash;
        string[] origins;
        long revision;
        await using (var command = new NpgsqlCommand("SELECT * FROM platform.get_installation_schema_candidate(@tenant,@work,@token)", connection, transaction))
        {
            command.Parameters.AddWithValue("tenant", tenant);
            command.Parameters.AddWithValue("work", work);
            command.Parameters.AddWithValue("token", token);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            var source = reader.GetString(0);
            if (!ManifestUrlIdentity.TryCanonicalize(source, out var canonical) || source != canonical)
                throw new InvalidDataException("INSTALL_SNAPSHOT_MISMATCH");
            manifest = new([.. reader.GetFieldValue<byte[]>(1)], new Uri(source, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
            sidecar = new([.. reader.GetFieldValue<byte[]>(3)], new Uri(reader.GetString(2), new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
            hash = reader.GetString(4);
            origins = reader.GetFieldValue<string[]>(5);
            revision = reader.GetInt64(6);
        }
        var trust = await InstallationTrustHeadReader.ReadLockedAsync(connection, transaction, ct);
        if (trust.Revision != revision) throw new InvalidDataException("INSTALL_SNAPSHOT_MISMATCH");
        var publisher = PublisherVerifier.Verify(manifest, sidecar, trust, exactSidecar: true);
        var validated = ManifestValidator.Validate(manifest.Bytes.AsMemory(), publisher);
        var projection = InstallationManifestProjection.Create(validated);
        if (projection.ManifestHash != hash || !projection.CrossOriginSchemaOrigins.SequenceEqual(origins))
            throw new InvalidDataException("INSTALL_SNAPSHOT_MISMATCH");
        return validated;
    }
}
