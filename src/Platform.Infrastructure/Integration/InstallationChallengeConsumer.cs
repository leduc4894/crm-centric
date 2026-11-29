using System.Buffers.Text;
using System.Data;
using System.Security.Cryptography;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Internal, unregistered primitive. The caller must retain and commit the same
// transaction as the guarded activation effect. The key/generation association
// must be established by a trusted provider before this can be used in production.
internal static class InstallationChallengeConsumer
{
    internal static async Task<bool> VerifyAndConsumeAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,Guid tenant,Guid installation,Guid work,long token,
        string issuer,string subject,Guid generation,IssuedInstallationChallenge challenge,ReadOnlyMemory<byte> response,ReadOnlyMemory<byte> key,CancellationToken ct)
    {
        if (transaction.Connection!=connection || transaction.IsolationLevel!=IsolationLevel.ReadCommitted) throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        if (generation==Guid.Empty || challenge.InstallationId!=installation || challenge.Nonce.Length!=43 || !Base64Url.IsValid(challenge.Nonce)) return false;
        var nonce=new byte[32];
        try
        {
            if (!Base64Url.TryDecodeFromChars(challenge.Nonce,nonce,out var written) || written!=32 || Base64Url.EncodeToString(nonce)!=challenge.Nonce) return false;
            var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct);
            if (proof is null) return false;
            var trust=await InstallationTrustHeadReader.ReadLockedAsync(connection,transaction,ct);
            var projection=InstallationManifestProjection.Create(proof.Proof.Manifest);
            if (projection.ModuleId!=challenge.ModuleId || projection.ManifestHash!=challenge.ManifestHash) return false;
            var hash=SHA256.HashData(nonce); long issued,expires,now;
            await using (var command=new NpgsqlCommand("SELECT * FROM platform.get_installation_challenge(@tenant,@installation,@work,@token,@issuer,@subject,@challenge)",connection,transaction))
            {
                command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("installation",installation); command.Parameters.AddWithValue("work",work);
                command.Parameters.AddWithValue("token",token); command.Parameters.AddWithValue("issuer",issuer); command.Parameters.AddWithValue("subject",subject); command.Parameters.AddWithValue("challenge",challenge.ChallengeId);
                await using var reader=await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) return false;
                issued=reader.GetInt64(0); expires=reader.GetInt64(1); now=reader.GetInt64(2);
                if (!CryptographicOperations.FixedTimeEquals(hash,reader.GetFieldValue<byte[]>(3)) || reader.GetString(4)!=projection.ManifestHash ||
                    reader.GetInt64(5)!=trust.Revision || reader.GetInt64(6)!=proof.ApprovalRevision || reader.GetGuid(7)!=generation ||
                    issued!=challenge.IssuedAt || expires!=challenge.ExpiresAt) return false;
            }
            var binding=new InstallationChallengeBinding(projection.ModuleId,challenge.ChallengeId,installation,projection.ManifestHash,challenge.Nonce,issued,expires);
            if (!InstallationChallengeVerifier.Verify(response,key.Span,binding,now)) return false;
            await using var consume=new NpgsqlCommand("SELECT platform.consume_installation_challenge(@tenant,@installation,@work,@token,@issuer,@subject,@approval,@trust,@generation,@challenge,@hash)",connection,transaction);
            consume.Parameters.AddWithValue("tenant",tenant); consume.Parameters.AddWithValue("installation",installation); consume.Parameters.AddWithValue("work",work);
            consume.Parameters.AddWithValue("token",token); consume.Parameters.AddWithValue("issuer",issuer); consume.Parameters.AddWithValue("subject",subject);
            consume.Parameters.AddWithValue("approval",proof.ApprovalRevision); consume.Parameters.AddWithValue("trust",trust.Revision); consume.Parameters.AddWithValue("generation",generation);
            consume.Parameters.AddWithValue("challenge",challenge.ChallengeId); consume.Parameters.AddWithValue("hash",hash);
            return await consume.ExecuteScalarAsync(ct) is true;
        }
        finally { CryptographicOperations.ZeroMemory(nonce); }
    }
}
