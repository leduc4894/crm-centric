using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// No outbound calls here. The caller retains this transaction until commit and
// must separately enforce bootstrap egress permits before obtaining either body.
internal static class InstallationSignedManifestStore
{
    internal static async Task<bool> StoreAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid tenant, Guid work, long token, FetchResult manifest, FetchResult sidecar, CancellationToken ct)
    {
        if (transaction.Connection != connection || transaction.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        if (!ManifestUrlIdentity.TryCanonicalize(manifest.FinalUri.OriginalString, out var source) || source != manifest.FinalUri.OriginalString)
            throw new InvalidDataException("INSTALL_MANIFEST_URL_INVALID");
        // Membership/staff locks precede trust head and installation/work locks.
        await using (var actor = new NpgsqlCommand("SELECT platform.lock_installation_actor(@tenant,@work)", connection, transaction))
        {
            actor.Parameters.AddWithValue("tenant", tenant);
            actor.Parameters.AddWithValue("work", work);
            if (await actor.ExecuteScalarAsync(ct) is not true) return false;
        }
        var trust = await InstallationTrustHeadReader.ReadLockedAsync(connection, transaction, ct);
        var publisher = PublisherVerifier.Verify(manifest, sidecar, trust, exactSidecar: true);
        var validated = ManifestValidator.Validate(manifest.Bytes.AsMemory(), publisher);
        var projection = InstallationManifestProjection.Create(validated);
        await using var command = new NpgsqlCommand("""
            SELECT platform.store_installation_signed_manifest(@tenant,@work,@token,@trust,@bytes,@module,@version,@hash,@scopes,@origins,@schema_origins,@source,@sidecar,@key,@sidecar_url)
            """, connection, transaction);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("work", work);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("trust", trust.Revision);
        command.Parameters.AddWithValue("bytes", manifest.Bytes.ToArray());
        command.Parameters.AddWithValue("module", projection.ModuleId);
        command.Parameters.AddWithValue("version", projection.Version);
        command.Parameters.AddWithValue("hash", projection.ManifestHash);
        command.Parameters.AddWithValue("scopes", projection.RequestedScopes.ToArray());
        command.Parameters.AddWithValue("origins", projection.RequestedOrigins.ToArray());
        command.Parameters.AddWithValue("schema_origins", projection.CrossOriginSchemaOrigins.ToArray());
        command.Parameters.AddWithValue("source", source);
        command.Parameters.AddWithValue("sidecar", sidecar.Bytes.ToArray());
        command.Parameters.AddWithValue("key", publisher.KeyId);
        command.Parameters.AddWithValue("sidecar_url", sidecar.FinalUri.OriginalString);
        return await command.ExecuteScalarAsync(ct) is true;
    }
}
