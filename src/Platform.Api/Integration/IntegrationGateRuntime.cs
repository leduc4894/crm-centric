using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Platform.Infrastructure.Integration;
using Platform.Infrastructure.Persistence;

namespace Platform.Api.Integration;

// The production runtime stays closed until an independent restore-safety
// anchor covering security-relevant mutations has been established.
internal sealed class IntegrationGateRuntime : IIntegrationGateRuntime,IDisposable
{
    private readonly string connectionString,role,applicationRole,issuer,audience,introspectionClientId;
    private readonly IReadOnlyCollection<SecurityKey> keys;
    private readonly IReadOnlyCollection<string> algorithms;
    private readonly IntegrationIntrospectionClient introspection;
    private readonly IntegrationJwksClient? jwks;
    private readonly Func<Guid,Guid,CancellationToken,Task<VaultReplayTimeEvidence?>> reserveReplay;
    private readonly Func<X509Certificate2,IntegrationReceiverCertificateEvidence?> verifyPeer;
    private readonly Func<bool> profileFresh;
    private readonly bool restoreSafetyEstablished;
    private readonly bool requireAuthorizedParty;
    private readonly Func<CancellationToken,Task<bool>> recoveryBarrier;
    private readonly Func<Guid,Guid,CancellationToken,Task<bool>> replayPolicy;
    private byte[]? secret;

    private IntegrationGateRuntime(string connectionString,string role,string applicationRole,string issuer,string audience,IReadOnlyCollection<SecurityKey> keys,
        IReadOnlyCollection<string> algorithms,IntegrationIntrospectionClient introspection,string introspectionClientId,byte[] secret,VaultKv2SecretStore vault,
        Func<X509Certificate2,IntegrationReceiverCertificateEvidence?> verifyPeer,Func<bool> profileFresh,IntegrationJwksClient? jwks=null,bool restoreSafetyEstablished=false,
        Func<CancellationToken,Task<bool>>? recoveryBarrier=null,Func<Guid,Guid,CancellationToken,Task<bool>>? replayPolicy=null,bool requireAuthorizedParty=false,
        VaultReplayWitness? replayWitness=null,bool fixtureSingleStore=false)
    {
        var options=new NpgsqlConnectionStringBuilder(connectionString) { Pooling=false,IncludeErrorDetail=false,LogParameters=false,Enlist=false,Multiplexing=false };
        this.connectionString=options.ConnectionString; this.role=role; this.applicationRole=applicationRole; this.issuer=issuer; this.audience=audience;
        this.keys=keys; this.algorithms=algorithms; this.introspection=introspection; this.introspectionClientId=introspectionClientId;
        this.reserveReplay=replayWitness is not null
            ? (receiver,check,ct) => vault.ReserveWitnessedAuthorizationCheckAsync(replayWitness,receiver,check,ct)
            : fixtureSingleStore ? vault.ReserveAuthorizationCheckWithTimeAsync : (_,_,_) => Task.FromResult<VaultReplayTimeEvidence?>(null);
        this.secret=secret.ToArray(); this.verifyPeer=verifyPeer; this.profileFresh=profileFresh; this.jwks=jwks; this.restoreSafetyEstablished=restoreSafetyEstablished;
        this.recoveryBarrier=recoveryBarrier ?? (_ => Task.FromResult(false));
        this.requireAuthorizedParty=requireAuthorizedParty;
        this.replayPolicy=replayPolicy ?? ((_,_,_) => Task.FromResult(false));
    }

    // The callback seam is limited to isolated tests and is never wired by API startup.
    internal static IntegrationGateRuntime CreateFixture(string connectionString,string role,string applicationRole,string issuer,string audience,IReadOnlyCollection<SecurityKey> keys,
        IReadOnlyCollection<string> algorithms,IntegrationIntrospectionClient introspection,string introspectionClientId,byte[] secret,VaultKv2SecretStore vault,
        Func<X509Certificate2,IntegrationReceiverCertificateEvidence?> verifyPeer,Func<bool> profileFresh,bool restoreSafetyEstablished=true,Func<CancellationToken,Task<bool>>? recoveryBarrier=null,
        Func<Guid,Guid,CancellationToken,Task<bool>>? replayPolicy=null,VaultReplayWitness? replayWitness=null) =>
        new(connectionString,role,applicationRole,issuer,audience,keys,algorithms,introspection,introspectionClientId,secret,vault,verifyPeer,profileFresh,
            restoreSafetyEstablished:restoreSafetyEstablished,recoveryBarrier:recoveryBarrier ?? (_ => Task.FromResult(true)),replayPolicy:replayPolicy ?? ((_,_,_) => Task.FromResult(true)),replayWitness:replayWitness,fixtureSingleStore:true);

    internal static IntegrationGateRuntime CreateFixtureWithJwks(string connectionString,string role,string applicationRole,string issuer,string audience,IntegrationJwksClient jwks,
        IntegrationIntrospectionClient introspection,string introspectionClientId,byte[] secret,VaultKv2SecretStore vault,
        Func<X509Certificate2,IntegrationReceiverCertificateEvidence?> verifyPeer,Func<bool> profileFresh) =>
        new(connectionString,role,applicationRole,issuer,audience,[],[SecurityAlgorithms.RsaSha256],introspection,introspectionClientId,secret,vault,verifyPeer,profileFresh,jwks,restoreSafetyEstablished:true,recoveryBarrier:_ => Task.FromResult(true),replayPolicy:(_,_,_) => Task.FromResult(true),fixtureSingleStore:true);

    internal static IntegrationGateRuntime CreateOperator(string connectionString,string role,string applicationRole,string issuer,string audience,IReadOnlyCollection<SecurityKey> keys,
        IntegrationIntrospectionClient introspection,string introspectionClientId,byte[] secret,VaultKv2SecretStore vault,X509Certificate2 receiverRoot,Func<bool> profileFresh,Func<CancellationToken,Task<bool>>? recoveryBarrier=null,bool requireAuthorizedParty=false) =>
        new(connectionString,role,applicationRole,issuer,audience,keys,[SecurityAlgorithms.RsaSha256],introspection,introspectionClientId,secret,vault,
            peer => IntegrationReceiverCertificateVerifier.VerifyChain(peer,[receiverRoot],DateTimeOffset.UtcNow),profileFresh,recoveryBarrier:recoveryBarrier,replayPolicy:vault.ReplayPolicyIsSafeAsync,requireAuthorizedParty:requireAuthorizedParty);

    internal static IntegrationGateRuntime CreateOperatorWithJwks(string connectionString,string role,string applicationRole,string issuer,string audience,IntegrationJwksClient jwks,
        IntegrationIntrospectionClient introspection,string introspectionClientId,byte[] secret,VaultKv2SecretStore vault,X509Certificate2 receiverRoot,Func<bool> profileFresh,Func<CancellationToken,Task<bool>>? recoveryBarrier=null,bool requireAuthorizedParty=false) =>
        new(connectionString,role,applicationRole,issuer,audience,[],[SecurityAlgorithms.RsaSha256],introspection,introspectionClientId,secret,vault,
            peer => IntegrationReceiverCertificateVerifier.VerifyChain(peer,[receiverRoot],DateTimeOffset.UtcNow),profileFresh,jwks,recoveryBarrier:recoveryBarrier,replayPolicy:vault.ReplayPolicyIsSafeAsync,requireAuthorizedParty:requireAuthorizedParty);

    internal Task<VerifiedIntegrationActionToken?> ValidateTokenAsync(string token,IReadOnlyCollection<SecurityKey>? liveKeys=null) =>
        IntegrationActionTokenValidator.ValidateAsync(token,issuer,audience,liveKeys ?? keys,algorithms,requireAuthorizedParty);

    public async Task<IntegrationAuthorizationDecisionResult?> CheckAsync(X509Certificate2 peer,AuthorizationGateInput input,Guid correlation,CancellationToken ct)
    {
        var held=Volatile.Read(ref secret) ?? throw new ObjectDisposedException(nameof(IntegrationGateRuntime));
        if (!restoreSafetyEstablished) throw new IntegrationAuthorizationDecisionException(correlation==Guid.Empty ? Guid.NewGuid() : correlation);
        if (!await recoveryBarrier(ct)) throw new IntegrationAuthorizationDecisionException(correlation==Guid.Empty ? Guid.NewGuid() : correlation);
        if (correlation==Guid.Empty || !profileFresh()) return null;
        var peerEvidence=verifyPeer(peer); if (peerEvidence is null) return null;
        using var liveKeys=jwks is null ? null : await jwks.FetchAsync(correlation,ct);
        bool Fresh() => profileFresh() && (liveKeys is null || liveKeys.IsFresh);
        var token=await ValidateTokenAsync(input.Token,liveKeys?.Keys);
        if (token is null || !Fresh()) return null;
        await using var connection=new NpgsqlConnection(connectionString); await connection.OpenAsync(ct);
        await DatabaseRoleGrants.ValidateIntegrationGateRuntimeSelfAsync(connection,role,applicationRole,ct);
        await using (var logging=new NpgsqlCommand("SELECT platform.gate_sensitive_logging_safe()",connection))
            if (await logging.ExecuteScalarAsync(ct) is not true) throw new IntegrationAuthorizationDecisionException(correlation);
        var trust=await IntegrationReceiverTrustStore.ReadCandidateAsync(connection,ct); if (trust is null) return null;
        var binding=IntegrationReceiverMapping.Resolve(trust,peerEvidence,token.Issuer,token.ClientId,token.Audience); if (binding is null || !Fresh()) return null;
        using var live=await IntegrationIntrospectionEvidence.ObtainAsync(introspection,input,token,binding.ReceiverId,binding.Revision,introspectionClientId,held,correlation,ct);
        if (live is null || !Fresh()) return null;
        if (!await replayPolicy(binding.ReceiverId,input.CheckId,ct)) throw new IntegrationAuthorizationDecisionException(correlation);
        var replay=await reserveReplay(binding.ReceiverId,input.CheckId,ct);
        if (replay is null || !Fresh()) return null;
        if (!await replayPolicy(binding.ReceiverId,input.CheckId,ct)) throw new IntegrationAuthorizationDecisionException(correlation);
        var decision=await IntegrationAuthorizationDecision.CommitAsync(connection,binding,peerEvidence,input,token,replay,live,correlation,ct);
        if (!await recoveryBarrier(ct) || !await replayPolicy(binding.ReceiverId,input.CheckId,ct)) throw new IntegrationAuthorizationDecisionException(correlation);
        return decision is not null && Fresh() && live.IsFreshForCommit && replay.IsFreshForCommit(DateTimeOffset.UtcNow) ? decision : null;
    }

    public void Dispose() { var value=Interlocked.Exchange(ref secret,null); if (value is not null) CryptographicOperations.ZeroMemory(value); }
    public override string ToString() => nameof(IntegrationGateRuntime);
}
