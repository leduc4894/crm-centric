using System.Data;
using System.Security.Cryptography;
using Npgsql;
using NpgsqlTypes;

namespace Platform.Infrastructure.Integration;

// Unregistered internal adapter. The caller keeps the transaction through
// commit and treats commit failure as unknown, never as successful storage.
internal static class InstallationSchemaSnapshotStore
{
    internal static async Task<bool> StoreAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,Guid tenant,Guid work,long token,
        LoadedInstallationSchemas loaded,CancellationToken ct)
    {
        if (transaction.Connection!=connection || transaction.IsolationLevel!=IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        var current=await InstallationSchemaCandidateReader.ReadAsync(connection,transaction,tenant,work,token,ct);
        if (current is null) return false;
        if (current.Publisher.ManifestHash!=loaded.Manifest.Publisher.ManifestHash || loaded.Schemas.Count!=current.SchemaReferences.Length)
            throw new InvalidDataException("INSTALL_SNAPSHOT_MISMATCH");
        var documents=new Dictionary<string,ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        for (var i=0;i<loaded.Schemas.Count;i++)
        {
            var schema=loaded.Schemas[i]; var expected=current.SchemaReferences[i];
            if (!string.Equals(schema.Reference.Uri.OriginalString,expected.Uri.OriginalString,StringComparison.Ordinal) ||
                schema.Reference.Version!=expected.Version || schema.Reference.Sha256!=expected.Sha256 ||
                schema.Bytes.Length>SafeFetchClient.SchemaLimit || Convert.ToHexStringLower(SHA256.HashData(schema.Bytes.AsSpan()))!=expected.Sha256)
                throw new InvalidDataException("INSTALL_SNAPSHOT_MISMATCH");
            var key=expected.Uri.AbsoluteUri;
            if (documents.TryGetValue(key,out var prior) && !prior.Span.SequenceEqual(schema.Bytes.AsSpan()))
                throw new InvalidDataException("INSTALL_SNAPSHOT_MISMATCH");
            documents[key]=schema.Bytes.AsMemory();
        }
        PinnedSchemaGraph.Validate(documents,PinnedSchemaGraph.DefaultBytesPerDocument);
        await using var command=new NpgsqlCommand("SELECT platform.store_installation_schemas(@tenant,@work,@token,@hash,@trust,@uris,@versions,@origins,@bytes)",connection,transaction);
        command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("work",work); command.Parameters.AddWithValue("token",token);
        command.Parameters.AddWithValue("hash",current.Publisher.ManifestHash); command.Parameters.AddWithValue("trust",current.Publisher.TrustRevision);
        command.Parameters.AddWithValue("uris",current.SchemaReferences.Select(s => s.Uri.OriginalString).ToArray());
        command.Parameters.AddWithValue("versions",current.SchemaReferences.Select(s => s.Version).ToArray());
        command.Parameters.AddWithValue("origins",current.SchemaReferences.Select(s => InstallationManifestProjection.Origin(s.Uri)).Distinct(StringComparer.Ordinal).ToArray());
        command.Parameters.AddWithValue("bytes",NpgsqlDbType.Array|NpgsqlDbType.Bytea,loaded.Schemas.Select(s => s.Bytes.ToArray()).ToArray());
        return await command.ExecuteScalarAsync(ct) is true;
    }
}
