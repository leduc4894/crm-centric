using System.Data;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record InstallationActivationContext(Guid Tenant, Guid Installation, Guid Work, long LeaseToken,
    string Issuer, string Subject, Guid Generation)
{
    public override string ToString() => nameof(InstallationActivationContext);
}

// Evidence only: a caller must verify independent receiver/issuer authorization
// and commit the guarded activation effect in the SAME transaction as consume.
// This class is unregistered and cannot activate anything by itself.
internal sealed class InstallationActivationEvidence : IDisposable
{
    private VaultSecret? secret;
    private InstallationActivationResponse? response;
    private readonly InstallationActivationContext context;
    private readonly Guid healthPermit;
    private readonly IssuedInstallationChallenge challenge;

    internal InstallationActivationEvidence(Guid tenant,Guid installation,Guid work,long token,string issuer,string subject,Guid generation,Guid healthPermit,
        IssuedInstallationChallenge challenge,VaultSecret secret,InstallationActivationResponse response)
    { context=new(tenant,installation,work,token,issuer,subject,generation); this.healthPermit=healthPermit; this.challenge=challenge; this.secret=secret; this.response=response; }

    internal async Task<bool> VerifyAndConsumeAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,InstallationActivationContext expected,CancellationToken ct)
    {
        if (transaction.Connection!=connection || transaction.IsolationLevel!=IsolationLevel.ReadCommitted) throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        if (expected != context) return false;
        var (tenant,installation,work,token,issuer,subject,generation)=context;
        var heldSecret=secret ?? throw new ObjectDisposedException(nameof(InstallationActivationEvidence));
        var heldResponse=response ?? throw new ObjectDisposedException(nameof(InstallationActivationEvidence));
        var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct);
        if (proof is null) return false;
        var health=InstallationActivationTarget.SelectAuthorized(proof.Proof.Manifest,"health",proof.ApprovedOrigins,proof.Proof.AllowedOrigins);
        await using (var guard=new NpgsqlCommand("SELECT platform.guard_installation_health_evidence(@tenant,@installation,@work,@token,@issuer,@subject,@generation,@permit,@target)",connection,transaction))
        {
            guard.Parameters.AddWithValue("tenant",tenant); guard.Parameters.AddWithValue("installation",installation); guard.Parameters.AddWithValue("work",work); guard.Parameters.AddWithValue("token",token);
            guard.Parameters.AddWithValue("issuer",issuer); guard.Parameters.AddWithValue("subject",subject); guard.Parameters.AddWithValue("generation",generation); guard.Parameters.AddWithValue("permit",healthPermit);
            guard.Parameters.AddWithValue("target",SHA256.HashData(Encoding.UTF8.GetBytes(health.OriginalString)));
            if (await guard.ExecuteScalarAsync(ct) is not true) return false;
        }
        return await InstallationChallengeConsumer.VerifyAndConsumeAsync(connection,transaction,tenant,installation,work,token,issuer,subject,generation,challenge,heldResponse.Bytes,heldSecret.Bytes,ct);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref response,null)?.Dispose();
        Interlocked.Exchange(ref secret,null)?.Dispose();
    }
    public override string ToString() => nameof(InstallationActivationEvidence);
}

internal static class InstallationActivationPreflight
{
    internal static async Task<InstallationActivationEvidence> RunAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,string issuer,string subject,
        VaultKv2SecretStore provider,InstallationActivationCapabilityClient connector,InstallationActivationHttpClient http,CancellationToken ct)
    {
        var correlation=Guid.NewGuid(); CredentialIntent intent;
        await using (var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
        {
            var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct);
            var found=proof is null ? null : await InstallationCredentialIntentStore.ReadAsync(connection,transaction,tenant,installation,work,token,issuer,subject,ct);
            if (proof is null || found is null || found.State!="stored" || found.VaultVersion!=1 || found.ApprovalRevision!=proof.ApprovalRevision ||
                found.Fingerprint!=InstallationCredentialIntentStore.Fingerprint(tenant,installation,issuer,subject,proof))
                throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",correlation,new InvalidOperationException());
            intent=found;
            await transaction.CommitAsync(ct);
        }
        VaultSecret? secret=null; InstallationActivationResponse? response=null;
        try
        {
            secret=await provider.ReadExactAsync(new(intent.OperationId,intent.GenerationId,"challenge",intent.Fingerprint),1,ct);
            var challenge=await InstallationChallengeIssuer.IssueAsync(connection,tenant,installation,work,token,issuer,subject,intent.GenerationId,ct);
            if (challenge is null) throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",correlation,new InvalidOperationException());
            using (var permit=await connector.IssueAsync(tenant,installation,work,token,issuer,subject,"challenge",correlation,ct))
                response=await http.ChallengeAsync(connector,permit,challenge,ct);
            Guid healthPermit;
            using (var permit=await connector.IssueAsync(tenant,installation,work,token,issuer,subject,"health",correlation,ct))
            {
                healthPermit=permit.Permit;
                if (!await http.HealthAsync(connector,permit,ct)) throw new BootstrapProcessingException("INSTALL_HEALTH_UNAVAILABLE",correlation,new InvalidDataException());
            }
            var result=new InstallationActivationEvidence(tenant,installation,work,token,issuer,subject,intent.GenerationId,healthPermit,challenge,secret,response);
            secret=null; response=null; return result;
        }
        finally { response?.Dispose(); secret?.Dispose(); }
    }
}
