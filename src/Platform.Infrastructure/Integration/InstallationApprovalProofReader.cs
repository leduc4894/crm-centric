using System.Data;
using System.Security.Cryptography;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record VerifiedInstallationApprovalProof(ValidatedManifest Manifest,IReadOnlyList<SchemaSnapshot> Schemas,string[] AllowedOrigins);

// Internal only. The caller must retain this transaction through the guarded
// approval effect; proof verification alone grants no scopes or credentials.
internal static class InstallationApprovalProofReader
{
    internal static async Task<VerifiedInstallationApprovalProof?> ReadAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        Guid tenant,Guid installation,string issuer,string subject,CancellationToken ct,bool activation=false,bool activeAction=false,bool issuerWorker=false)
    {
        if (transaction.Connection!=connection || transaction.IsolationLevel!=IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        FetchResult manifest,sidecar; string hash,module,version; string[] scopes,origins,schemaOrigins,allowed,uris,versions,hashes;
        byte[][] bytes; long revision;
        if (activation && activeAction || issuerWorker && (!activation || activeAction)) throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        var sql=activeAction ? "SELECT * FROM platform.lock_installation_action_proof(@tenant,@installation,@issuer,@subject)" : activation ? "SELECT * FROM platform.lock_installation_activation_proof(@tenant,@installation,@issuer,@subject)" : "SELECT * FROM platform.lock_installation_approval_proof(@tenant,@installation,@issuer,@subject)";
        await using (var command=new NpgsqlCommand(sql,connection,transaction))
        {
            command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("installation",installation);
            command.Parameters.AddWithValue("issuer",issuer); command.Parameters.AddWithValue("subject",subject);
            await using var reader=await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            var source=reader.GetString(0);
            if (!ManifestUrlIdentity.TryCanonicalize(source,out var canonical) || source!=canonical) throw new InvalidDataException("INSTALL_SNAPSHOT_MISMATCH");
            manifest=new([.. reader.GetFieldValue<byte[]>(1)],new Uri(source,new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization=true }));
            sidecar=new([.. reader.GetFieldValue<byte[]>(3)],new Uri(reader.GetString(2),new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization=true }));
            hash=reader.GetString(4); module=reader.GetString(5); version=reader.GetString(6);
            scopes=reader.GetFieldValue<string[]>(7); origins=reader.GetFieldValue<string[]>(8); schemaOrigins=reader.GetFieldValue<string[]>(9);
            revision=reader.GetInt64(10); allowed=reader.GetFieldValue<string[]>(11); uris=reader.GetFieldValue<string[]>(12);
            versions=reader.GetFieldValue<string[]>(13); hashes=reader.GetFieldValue<string[]>(14); bytes=reader.GetFieldValue<byte[][]>(15);
        }
        var trust=await InstallationTrustHeadReader.ReadLockedAsync(connection,transaction,ct,gate:activeAction,issuerWorker:issuerWorker);
        if (trust.Revision!=revision) throw new InvalidDataException("INSTALL_SNAPSHOT_MISMATCH");
        var publisher=PublisherVerifier.Verify(manifest,sidecar,trust,exactSidecar:true);
        var candidate=ManifestValidator.Validate(manifest.Bytes.AsMemory(),publisher);
        var projection=InstallationManifestProjection.Create(candidate);
        if (projection.ManifestHash!=hash || projection.ModuleId!=module || projection.Version!=version ||
            !projection.RequestedScopes.SequenceEqual(scopes) || !projection.RequestedOrigins.SequenceEqual(origins) ||
            !projection.CrossOriginSchemaOrigins.SequenceEqual(schemaOrigins) || uris.Length!=candidate.SchemaReferences.Length ||
            versions.Length!=uris.Length || hashes.Length!=uris.Length || bytes.Length!=uris.Length)
            throw new InvalidDataException("INSTALL_SNAPSHOT_MISMATCH");
        _=InstallationEgressPolicyProfile.Validate(allowed);
        var schemas=new List<SchemaSnapshot>(uris.Length);
        var documents=new Dictionary<string,ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        for (var i=0;i<uris.Length;i++)
        {
            var reference=candidate.SchemaReferences[i];
            if (uris[i]!=reference.Uri.OriginalString || versions[i]!=reference.Version || hashes[i]!=reference.Sha256 || bytes[i].Length>SafeFetchClient.SchemaLimit ||
                Convert.ToHexStringLower(SHA256.HashData(bytes[i]))!=reference.Sha256)
                throw new InvalidDataException("INSTALL_SNAPSHOT_MISMATCH");
            var key=reference.Uri.AbsoluteUri;
            if (documents.TryGetValue(key,out var prior) && !prior.Span.SequenceEqual(bytes[i])) throw new InvalidDataException("INSTALL_SNAPSHOT_MISMATCH");
            documents[key]=bytes[i]; schemas.Add(new(reference,[.. bytes[i]]));
        }
        PinnedSchemaGraph.Validate(documents,PinnedSchemaGraph.DefaultBytesPerDocument);
        return new(candidate,schemas,allowed);
    }
}
