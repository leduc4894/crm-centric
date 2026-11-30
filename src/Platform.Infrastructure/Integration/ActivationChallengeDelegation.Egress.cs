using System.Data;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Npgsql;
using Platform.Infrastructure.Persistence;

namespace Platform.Infrastructure.Integration;

internal sealed partial class ActivationChallengeDelegation
{
    internal async Task<InstallationActivationResponse> SendChallengeAsync(NpgsqlConnection executor,SslStream server,
        IReadOnlyCollection<X509Certificate2> roots,InstallationActivationHttpClient http,IssuedInstallationChallenge challenge,CancellationToken ct)
    {
        BootstrapProcessingException Denied() => new("INSTALL_CHALLENGE_DELEGATION_DENIED",id,new InvalidOperationException());
        var peer=IssuerAuthorityLeaseReader.VerifyPeer(id,server,roots);
        if (!InstallationChallengeVerifier.Decode32(challenge.Nonce,out var nonce)) throw Denied();
        var permitNonce=RandomNumberGenerator.GetBytes(32);
        var started=Stopwatch.GetTimestamp();
        long remaining;
        string[] networks;
        try
        {
            await using var tx=await executor.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await DatabaseRoleGrants.ValidateChallengeAuthorityAsync(executor,tx,role,appRole,true,ct);
            await using (var logging=new NpgsqlCommand("SELECT current_setting('log_parameter_max_length')='0' AND current_setting('log_parameter_max_length_on_error')='0'",executor,tx))
                if (await logging.ExecuteScalarAsync(ct) is not true) throw Denied();
            await using var claim=new NpgsqlCommand("SELECT * FROM platform.claim_delegated_challenge_egress($1,$2,$3,$4,$5,$6,$7)",executor,tx);
            foreach (var value in new object[]{id,capability,Convert.FromHexString(peer.CertificateSha256),challenge.ChallengeId,SHA256.HashData(nonce),challengeTarget.OriginalString,permitNonce})
                claim.Parameters.Add(new NpgsqlParameter {Value=value});
            await using (var row=await claim.ExecuteReaderAsync(ct))
            {
                if (!await row.ReadAsync(ct) || row.GetString(0)!=challenge.ModuleId || row.GetGuid(1)!=challenge.InstallationId ||
                    row.GetString(2)!=challenge.ManifestHash || row.GetInt64(3)!=challenge.IssuedAt || row.GetInt64(4)!=challenge.ExpiresAt) throw Denied();
                remaining=row.GetInt64(5); networks=row.GetFieldValue<string[]>(6);
            }
            IssuerAuthorityLeaseReader.VerifyPeer(id,server,roots);
            if (remaining<=0 || remaining>5_000_000 || Stopwatch.GetElapsedTime(started)>=TimeSpan.FromMicroseconds(remaining)) throw Denied();
            try { await tx.CommitAsync(ct); }
            catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",id,error); }
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or TimeoutException)
        { throw new BootstrapProcessingException("INSTALL_CHALLENGE_UNAVAILABLE",id,error); }
        finally { CryptographicOperations.ZeroMemory(permitNonce); CryptographicOperations.ZeroMemory(nonce); }

        var budget=TimeSpan.FromMicroseconds(remaining)-Stopwatch.GetElapsedTime(started);
        if (budget<=TimeSpan.Zero) throw Denied();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        var attempted=0;
        async Task<Stream> Open(CancellationToken token)
        {
            if (Interlocked.Exchange(ref attempted,1)!=0) throw Denied();
            var policy=new FetchPolicy(challengeTarget,operatorPrivateNetworks:networks.Select(IPNetwork.Parse));
            policy.Validate(challengeTarget);
            var addresses=IPAddress.TryParse(challengeTarget.Host,out var literal) ? [literal] : await Dns.GetHostAddressesAsync(challengeTarget.IdnHost,token);
            if (addresses.Length==0 || addresses.Any(address=>!policy.Allows(address))) throw Denied();
            IssuerAuthorityLeaseReader.VerifyPeer(id,server,roots);
            if (Stopwatch.GetElapsedTime(started)>=TimeSpan.FromMicroseconds(remaining)) throw Denied();
            return await InstallationActivationCapabilityClient.OpenSocketAsync(addresses[0],challengeTarget.Port,token);
        }
        try { return await http.SendBoundChallengeAsync(challengeTarget,id,challenge,Open,deadline.Token); }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        { throw new BootstrapProcessingException("INSTALL_CHALLENGE_UNAVAILABLE",id,error); }
    }
}
