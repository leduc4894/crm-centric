using System.Buffers.Text;
using System.Data;
using System.Security.Cryptography;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record IssuedInstallationChallenge(Guid ChallengeId,string ModuleId,Guid InstallationId,string ManifestHash,string Nonce,long IssuedAt,long ExpiresAt)
{
    public override string ToString() => nameof(IssuedInstallationChallenge);
}

// Internal evidence only: generation is opaque and is not proof of a provider
// version. No network, HMAC verification or activation is performed here.
internal static class InstallationChallengeIssuer
{
    internal static async Task<IssuedInstallationChallenge?> IssueAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,
        string issuer,string subject,Guid generation,CancellationToken ct)
    {
        if (generation==Guid.Empty) return null;
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await using (var settings=new NpgsqlCommand("SELECT platform.bootstrap_sensitive_logging_safe() AND current_setting('fsync')='on' AND current_setting('full_page_writes')='on'",connection,transaction))
            if (await settings.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("INSTALL_CHALLENGE_CONFIGURATION_UNSAFE");
        await using (var durable=new NpgsqlCommand("SET LOCAL synchronous_commit=on",connection,transaction)) await durable.ExecuteNonQueryAsync(ct);
        var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct);
        if (proof is null) return null;
        var trust=await InstallationTrustHeadReader.ReadLockedAsync(connection,transaction,ct);
        var projection=InstallationManifestProjection.Create(proof.Proof.Manifest);
        var nonce=RandomNumberGenerator.GetBytes(32);
        try
        {
            var hash=SHA256.HashData(nonce); var challenge=Guid.NewGuid();
            await using (var command=new NpgsqlCommand("SELECT platform.issue_installation_challenge(@tenant,@installation,@work,@token,@issuer,@subject,@approval,@trust,@generation,@challenge,@hash)",connection,transaction))
            {
                command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("installation",installation); command.Parameters.AddWithValue("work",work);
                command.Parameters.AddWithValue("token",token); command.Parameters.AddWithValue("issuer",issuer); command.Parameters.AddWithValue("subject",subject);
                command.Parameters.AddWithValue("approval",proof.ApprovalRevision); command.Parameters.AddWithValue("trust",trust.Revision); command.Parameters.AddWithValue("generation",generation);
                command.Parameters.AddWithValue("challenge",challenge); command.Parameters.AddWithValue("hash",hash);
                if (await command.ExecuteScalarAsync(ct) is not true) return null;
            }
            long issued,expires,now;
            await using (var command=new NpgsqlCommand("SELECT * FROM platform.get_installation_challenge(@tenant,@installation,@work,@token,@issuer,@subject,@challenge)",connection,transaction))
            {
                command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("installation",installation); command.Parameters.AddWithValue("work",work);
                command.Parameters.AddWithValue("token",token); command.Parameters.AddWithValue("issuer",issuer); command.Parameters.AddWithValue("subject",subject); command.Parameters.AddWithValue("challenge",challenge);
                await using var reader=await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("INSTALL_CHALLENGE_MISMATCH");
                issued=reader.GetInt64(0); expires=reader.GetInt64(1); now=reader.GetInt64(2);
                if (!CryptographicOperations.FixedTimeEquals(hash,reader.GetFieldValue<byte[]>(3)) || reader.GetString(4)!=projection.ManifestHash ||
                    reader.GetInt64(5)!=trust.Revision || reader.GetInt64(6)!=proof.ApprovalRevision || reader.GetGuid(7)!=generation ||
                    issued<=0 || expires<=issued || expires-issued>120 || now<issued || now>=expires)
                    throw new InvalidOperationException("INSTALL_CHALLENGE_MISMATCH");
            }
            var result=new IssuedInstallationChallenge(challenge,projection.ModuleId,installation,projection.ManifestHash,Base64Url.EncodeToString(nonce),issued,expires);
            try { await transaction.CommitAsync(ct); }
            catch (Exception ex) { throw new InvalidOperationException("INSTALL_COMMIT_UNKNOWN",ex); }
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(nonce); }
    }
}
