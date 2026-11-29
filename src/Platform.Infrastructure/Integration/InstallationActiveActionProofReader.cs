using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record VerifiedInstallationActiveActionProof(VerifiedInstallationApprovalProof Proof,long ApprovalRevision,Guid GenerationId,string[] GrantedScopes,string[] ApprovedOrigins);

// Unregistered proof reader. The managed gate must authenticate the peer and
// token first, derive tenant and generation from trusted mapping, and retain
// these transaction locks through reservation and any commit.
internal static class InstallationActiveActionProofReader
{
    internal static async Task<VerifiedInstallationActiveActionProof?> ReadAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        Guid tenant,Guid installation,Guid generation,CancellationToken ct)
    {
        if (transaction.Connection!=connection || transaction.IsolationLevel!=IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        if (tenant==Guid.Empty || installation==Guid.Empty || generation==Guid.Empty) return null;
        string issuer,subject;
        await using (var candidate=new NpgsqlCommand("SELECT * FROM platform.get_installation_action_actor(@tenant,@installation,@generation)",connection,transaction))
        {
            candidate.Parameters.AddWithValue("tenant",tenant); candidate.Parameters.AddWithValue("installation",installation); candidate.Parameters.AddWithValue("generation",generation);
            await using var reader=await candidate.ExecuteReaderAsync(ct); if (!await reader.ReadAsync(ct)) return null;
            issuer=reader.GetString(0); subject=reader.GetString(1);
        }
        var proof=await InstallationApprovalProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct,activeAction:true);
        if (proof is null) return null;
        long revision; string hash; string[] schemaHashes,scopes,origins;
        await using (var command=new NpgsqlCommand("SELECT * FROM platform.get_installation_action_approval(@tenant,@installation,@issuer,@subject,@generation)",connection,transaction))
        {
            command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("installation",installation); command.Parameters.AddWithValue("issuer",issuer);
            command.Parameters.AddWithValue("subject",subject); command.Parameters.AddWithValue("generation",generation);
            await using var reader=await command.ExecuteReaderAsync(ct); if (!await reader.ReadAsync(ct)) return null;
            revision=reader.GetInt64(0); hash=reader.GetString(1); schemaHashes=reader.GetFieldValue<string[]>(2);
            scopes=reader.GetFieldValue<string[]>(3); origins=reader.GetFieldValue<string[]>(4);
        }
        var projection=InstallationManifestProjection.Create(proof.Manifest);
        var hashes=schemaHashes.ToHashSet(StringComparer.Ordinal); var scopeSet=scopes.ToHashSet(StringComparer.Ordinal); var originSet=origins.ToHashSet(StringComparer.Ordinal);
        if (revision<=0 || hash!=projection.ManifestHash || hashes.Count!=schemaHashes.Length || scopeSet.Count!=scopes.Length || originSet.Count!=origins.Length ||
            !hashes.SetEquals(proof.Schemas.Select(s => s.Reference.Sha256)) || !scopeSet.IsSubsetOf(projection.RequestedScopes) ||
            !originSet.IsSubsetOf(projection.RequestedOrigins) || !originSet.IsSubsetOf(proof.AllowedOrigins) || !projection.CrossOriginSchemaOrigins.All(originSet.Contains))
            throw new InvalidDataException("INSTALL_APPROVAL_MISMATCH");
        return new(proof,revision,generation,scopes,origins);
    }
}
