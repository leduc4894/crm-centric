using System.Data;
using System.Diagnostics;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Npgsql;
using Platform.Infrastructure.Persistence;

namespace Platform.Infrastructure.Integration;

internal sealed partial class ActivationChallengeDelegation
{
    private sealed record ResponseSubject(VaultSecretBinding Key,string Provider,string Module,Guid Installation,
        string Manifest,long Issued,long Expires);

    // The MAC matches the Vault key at read time. The later CRM observation
    // cannot attest that the provider still serves that version.
    internal async Task VerifyResponseAsync(NpgsqlConnection executor,SslStream server,IReadOnlyCollection<X509Certificate2> roots,
        VaultKv2SecretStore vault,IssuedInstallationChallenge challenge,ReadOnlyMemory<byte> response,CancellationToken ct)
    {
        BootstrapProcessingException Denied() => new("INSTALL_CHALLENGE_RESPONSE_DENIED",id,new InvalidOperationException());
        if (response.Length is <1 or >4096 || !InstallationChallengeVerifier.Decode32(challenge.Nonce,out var nonce)) throw Denied();
        var digest=SHA256.HashData(nonce);
        CryptographicOperations.ZeroMemory(nonce);

        async Task<(ResponseSubject Subject,long Now)> Inspect()
        {
            var peer=IssuerAuthorityLeaseReader.VerifyPeer(id,server,roots);
            await using var tx=await executor.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await DatabaseRoleGrants.ValidateChallengeAuthorityAsync(executor,tx,role,appRole,true,ct);
            await using (var safe=new NpgsqlCommand("SELECT current_setting('log_parameter_max_length')='0' AND current_setting('log_parameter_max_length_on_error')='0'",executor,tx))
                if (await safe.ExecuteScalarAsync(ct) is not true) throw Denied();
            await using var cmd=new NpgsqlCommand("SELECT * FROM platform.inspect_delegated_challenge_response($1,$2,$3,$4,$5)",executor,tx);
            foreach (var value in new object[] {id,capability,Convert.FromHexString(peer.CertificateSha256),challenge.ChallengeId,digest})
                cmd.Parameters.Add(new NpgsqlParameter { Value=value });
            var started=Stopwatch.GetTimestamp();
            ResponseSubject subject;
            long now,remaining;
            await using (var rows=await cmd.ExecuteReaderAsync(ct))
            {
                if (!await rows.ReadAsync(ct)) throw Denied();
                subject=new(new(rows.GetGuid(0),rows.GetGuid(1),"challenge",rows.GetString(2)),rows.GetString(3),rows.GetString(4),
                    rows.GetGuid(5),rows.GetString(6),rows.GetInt64(7),rows.GetInt64(8));
                now=rows.GetInt64(9); remaining=rows.GetInt64(10);
            }
            if (subject.Module!=challenge.ModuleId || subject.Installation!=challenge.InstallationId || subject.Manifest!=challenge.ManifestHash ||
                subject.Issued!=challenge.IssuedAt || subject.Expires!=challenge.ExpiresAt) throw Denied();
            await tx.CommitAsync(ct);
            if (remaining<=0 || Stopwatch.GetElapsedTime(started)>=TimeSpan.FromMicroseconds(remaining) || peer.ExpiresAt<=DateTimeOffset.UtcNow) throw Denied();
            return (subject,now);
        }
        try
        {
            var first=await Inspect();
            if (await vault.ReadProviderPinAsync(ct)!=first.Subject.Provider || !await vault.ChallengeReaderPolicyAsync(first.Subject.Key,ct)) throw Denied();
            using var key=await vault.ReadExactAsync(first.Subject.Key,1,ct);
            if (await vault.ReadProviderPinAsync(ct)!=first.Subject.Provider || !await vault.ChallengeReaderPolicyAsync(first.Subject.Key,ct)) throw Denied();
            var binding=new InstallationChallengeBinding(challenge.ModuleId,challenge.ChallengeId,challenge.InstallationId,challenge.ManifestHash,
                challenge.Nonce,challenge.IssuedAt,challenge.ExpiresAt);
            if (!InstallationChallengeVerifier.Verify(response,key.Bytes.Span,binding,first.Now)) throw Denied();
            var final=await Inspect();
            if (final.Subject!=first.Subject || final.Now>=challenge.ExpiresAt) throw Denied();
        }
        catch (BootstrapProcessingException error) when (error.Reason=="INSTALL_ISSUER_PEER_INVALID") { throw Denied(); }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or VaultSecretException or TimeoutException)
        { throw new BootstrapProcessingException("INSTALL_CHALLENGE_RESPONSE_UNAVAILABLE",id,error); }
    }
}
