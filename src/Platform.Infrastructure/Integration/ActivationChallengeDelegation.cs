using System.Buffers.Text;
using System.Data;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Npgsql;
using Platform.Infrastructure.Persistence;

namespace Platform.Infrastructure.Integration;

// One operator-issued capability for one authenticated peer. The worker never
// receives the capability or the executor database credential.
internal sealed partial class ActivationChallengeDelegation : IDisposable
{
    private readonly Guid id;
    private readonly byte[] capability;
    private readonly string role;
    private readonly string appRole;
    private readonly Uri challengeTarget;
    private readonly Uri? healthTarget;
    private ActivationChallengeDelegation(Guid id,byte[] capability,string role,string appRole,Uri challengeTarget,Uri? healthTarget)
    { this.id=id; this.capability=capability; this.role=role; this.appRole=appRole; this.challengeTarget=challengeTarget; this.healthTarget=healthTarget; }
    public void Dispose() => CryptographicOperations.ZeroMemory(capability);
    public override string ToString() => nameof(ActivationChallengeDelegation);

    internal static async Task<ActivationChallengeDelegation?> EnrollAsync(NpgsqlConnection owner,Guid tenant,Guid installation,Guid work,
        long lease,Guid generation,string executorRole,string appRole,byte[] peerSha256,CancellationToken ct,bool verifyResponse=false,bool sendChallenge=false,bool checkHealth=false,bool holdActivation=false)
    {
        if (peerSha256.Length!=32 || (sendChallenge && !verifyResponse) || (checkHealth && !sendChallenge)) return null;
        await using var tx=await owner.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await DatabaseRoleGrants.ValidateChallengeAuthorityAsync(owner,tx,executorRole,appRole,false,ct);
        await using (var scope=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true),set_config('synchronous_commit','on',true)",owner,tx))
        {
            scope.Parameters.Add(new NpgsqlParameter { Value=tenant.ToString() });
            await scope.ExecuteNonQueryAsync(ct);
        }
        string issuer,subject;
        await using (var actor=new NpgsqlCommand("""
            SELECT a.actor_issuer,a.actor_subject FROM platform.installations i JOIN platform.installation_approvals a
              ON (i.tenant_id,i.id,i.active_approval_revision)=(a.tenant_id,a.installation_id,a.approval_revision)
              WHERE i.tenant_id=$1 AND i.id=$2 AND i.phase='activating' FOR UPDATE OF i FOR SHARE OF a
            """,owner,tx))
        {
            actor.Parameters.Add(new NpgsqlParameter { Value=tenant });
            actor.Parameters.Add(new NpgsqlParameter { Value=installation });
            await using var rows=await actor.ExecuteReaderAsync(ct);
            if (!await rows.ReadAsync(ct)) return null;
            issuer=rows.GetString(0); subject=rows.GetString(1);
        }
        var proof=await InstallationActivationProofReader.ReadAsync(owner,tx,tenant,installation,issuer,subject,ct);
        var intent=await InstallationCredentialIntentStore.ReadAsync(owner,tx,tenant,installation,work,lease,issuer,subject,ct);
        if (proof is null || intent is null || intent.GenerationId!=generation || intent.State!="stored" || intent.VaultVersion!=1 ||
            intent.Fingerprint!=InstallationCredentialIntentStore.Fingerprint(tenant,installation,issuer,subject,proof)) return null;
        var target=InstallationActivationTarget.SelectAuthorized(proof.Proof.Manifest,"challenge",proof.ApprovedOrigins,proof.Proof.AllowedOrigins);
        var health=checkHealth ? InstallationActivationTarget.SelectAuthorized(proof.Proof.Manifest,"health",proof.ApprovedOrigins,proof.Proof.AllowedOrigins) : null;
        var id=Guid.NewGuid();
        var capability=RandomNumberGenerator.GetBytes(32);
        try
        {
            await using var save=new NpgsqlCommand("""
                INSERT INTO platform.activation_challenge_delegations(id,tenant_id,installation_id,work_id,lease,generation,actor_issuer,actor_subject,
                  login_oid,login_name,peer,capability_hash,evidence_hash,expires_at,verify_response,send_challenge,health_origin,health_target_hash)
                SELECT $1,$2,$3,$4,$5,$6,$7,$8,r.oid,r.rolname,$9,$10,p.evidence,clock_timestamp()+interval '60 seconds',$14,$15,$16,$17
                  FROM platform.lock_challenge_delegation_proof($2,$3,$4,$5,$7,$8,$6) p JOIN pg_roles r ON r.rolname=$11
                  WHERE EXISTS(SELECT FROM platform.installation_credential_deliveries d WHERE d.tenant_id=$2 AND d.installation_id=$3
                    AND d.work_id=$4 AND d.generation_id=$6 AND d.operation_id=$12 AND d.receiver_origin=$13)
                """,owner,tx);
            foreach (var value in new object[] {id,tenant,installation,work,lease,generation,issuer,subject,peerSha256,
                SHA256.HashData(capability),executorRole,intent.OperationId,InstallationManifestProjection.Origin(target),verifyResponse,sendChallenge})
                save.Parameters.Add(new NpgsqlParameter { Value=value });
            save.Parameters.Add(new NpgsqlParameter { NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Text,Value=health is null ? DBNull.Value : InstallationManifestProjection.Origin(health) });
            save.Parameters.Add(new NpgsqlParameter { NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Bytea,Value=health is null ? DBNull.Value : SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(health.OriginalString)) });
            if (await save.ExecuteNonQueryAsync(ct)!=1) return null;
            if (holdActivation)
            {
                // The installation row is already locked. Either both the hold and the
                // delegation commit, or neither does. Re-enrollment preserves the first ID.
                await using var hold=new NpgsqlCommand("""
                    UPDATE platform.installations SET activation_hold=coalesce(activation_hold,$3)
                    WHERE tenant_id=$1 AND id=$2 AND phase='activating' AND active_generation_id IS NULL
                    """,owner,tx);
                foreach (var value in new object[] {tenant,installation,id})
                    hold.Parameters.Add(new NpgsqlParameter { Value=value });
                if (await hold.ExecuteNonQueryAsync(ct)!=1) return null;
            }
            try { await tx.CommitAsync(ct); }
            catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",id,error); }
            return new(id,capability.ToArray(),executorRole,appRole,target,health);
        }
        finally { CryptographicOperations.ZeroMemory(capability); }
    }

    internal async Task<IssuedInstallationChallenge> IssueAsync(NpgsqlConnection executor,SslStream server,
        IReadOnlyCollection<X509Certificate2> roots,CancellationToken ct)
    {
        BootstrapProcessingException Denied() => new("INSTALL_CHALLENGE_DELEGATION_DENIED",id,new InvalidOperationException());
        var nonce=RandomNumberGenerator.GetBytes(32);
        try
        {
            var peer=IssuerAuthorityLeaseReader.VerifyPeer(id,server,roots);
            await using var tx=await executor.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await DatabaseRoleGrants.ValidateChallengeAuthorityAsync(executor,tx,role,appRole,true,ct);
            await using (var logging=new NpgsqlCommand("SELECT current_setting('log_parameter_max_length')='0' AND current_setting('log_parameter_max_length_on_error')='0'",executor,tx))
                if (await logging.ExecuteScalarAsync(ct) is not true) throw Denied();
            var challenge=Guid.NewGuid();
            await using var cmd=new NpgsqlCommand("SELECT * FROM platform.issue_delegated_installation_challenge($1,$2,$3,$4,$5)",executor,tx);
            foreach (var value in new object[] {id,capability,Convert.FromHexString(peer.CertificateSha256),challenge,SHA256.HashData(nonce)})
                cmd.Parameters.Add(new NpgsqlParameter { Value=value });
            IssuedInstallationChallenge result;
            await using (var rows=await cmd.ExecuteReaderAsync(ct))
            {
                if (!await rows.ReadAsync(ct)) throw Denied();
                result=new(challenge,rows.GetString(0),rows.GetGuid(1),rows.GetString(2),Base64Url.EncodeToString(nonce),rows.GetInt64(3),rows.GetInt64(4));
            }
            var current=IssuerAuthorityLeaseReader.VerifyPeer(id,server,roots);
            if (current.CertificateSha256!=peer.CertificateSha256 || current.ExpiresAt<=DateTimeOffset.UtcNow) throw Denied();
            // Fire the database deadline check after offline peer revalidation.
            await using (var check=new NpgsqlCommand("SET CONSTRAINTS platform.activation_challenge_fresh IMMEDIATE",executor,tx))
                await check.ExecuteNonQueryAsync(ct);
            if (current.ExpiresAt<=DateTimeOffset.UtcNow) throw Denied();
            try { await tx.CommitAsync(ct); }
            catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",id,error); }
            return result;
        }
        catch (PostgresException error) when (error.SqlState==PostgresErrorCodes.CheckViolation && error.ConstraintName=="activation_challenge_fresh") { throw Denied(); }
        catch (BootstrapProcessingException error) when (error.Reason=="INSTALL_ISSUER_PEER_INVALID") { throw Denied(); }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or TimeoutException)
        { throw new BootstrapProcessingException("INSTALL_CHALLENGE_AUTHORITY_UNAVAILABLE",id,error); }
        finally { CryptographicOperations.ZeroMemory(nonce); }
    }
}
