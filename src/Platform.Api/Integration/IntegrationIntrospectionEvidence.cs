using System.Security.Cryptography;
using System.Text;
using Platform.Infrastructure.Integration;

namespace Platform.Api.Integration;

// One-use, short-lived evidence bound to an already verified token and the
// exact receiver/request. It is NOT an authorization decision: final caller
// must lock and recheck the same trusted mapping/policy and reserve the check
// in the same transaction as any allow. No runtime registration exists.
internal sealed class IntegrationIntrospectionEvidence : IDisposable
{
    private IntegrationIntrospectionPayload? payload;
    private readonly VerifiedIntegrationActionToken verified;
    private readonly Guid receiver,check,actionRun;
    private readonly long policyRevision;
    private readonly string action,endpoint,requestHash;
    // 0=available, 1=being checked, 2=accepted, 3=closed.
    private int state;
    internal bool IsFreshForCommit => Volatile.Read(ref state)==2 && Volatile.Read(ref payload)?.IsFresh==true;

    private IntegrationIntrospectionEvidence(IntegrationIntrospectionPayload payload,VerifiedIntegrationActionToken verified,Guid receiver,long policyRevision,AuthorizationGateInput input)
    {
        this.payload=payload; this.verified=verified; this.receiver=receiver; this.policyRevision=policyRevision;
        check=input.CheckId; actionRun=input.ActionRunId; action=input.ActionId; endpoint=input.ActionEndpoint.OriginalString; requestHash=input.RequestHash;
    }

    internal static async Task<IntegrationIntrospectionEvidence?> ObtainAsync(IntegrationIntrospectionClient client,AuthorizationGateInput input,VerifiedIntegrationActionToken verified,
        Guid receiver,long policyRevision,string introspectionClientId,ReadOnlyMemory<byte> introspectionSecret,Guid correlation,CancellationToken ct)
    {
        if (receiver==Guid.Empty || policyRevision<=0 || correlation==Guid.Empty) return null;
        var expected=verified.TokenHash.ToArray(); IntegrationIntrospectionPayload? response=null;
        try
        {
            response=await client.IntrospectAsync(input.Token,expected,introspectionClientId,introspectionSecret,correlation,ct);
            if (!response.IsFresh || !IntegrationIntrospectionVerifier.Matches(response.Bytes,verified)) return null;
            var result=new IntegrationIntrospectionEvidence(response,verified,receiver,policyRevision,input);
            response=null; return result;
        }
        finally { CryptographicOperations.ZeroMemory(expected); response?.Dispose(); }
    }

    // Call after taking all final authorization locks, immediately before the
    // reservation and commit. Failed checks consume this evidence; retry needs
    // fresh introspection. A caller must also reject if it expires before commit.
    internal bool TryTake(AuthorizationGateInput input,Guid receiver,long policyRevision)
    {
        if (Interlocked.CompareExchange(ref state,1,0)!=0) return false;
        var valid=false;
        try
        {
            var held=Volatile.Read(ref payload);
            if (input is null || input.ActionEndpoint is null || input.Token is null || held is null || !held.IsFresh || receiver!=this.receiver || policyRevision!=this.policyRevision ||
                input.CheckId!=check || input.ActionRunId!=actionRun || input.ActionId!=action || input.ActionEndpoint.OriginalString!=endpoint || input.RequestHash!=requestHash) return false;
            var bytes=Encoding.UTF8.GetBytes(input.Token); byte[]? hash=null;
            try { hash=SHA256.HashData(bytes); valid=CryptographicOperations.FixedTimeEquals(hash,verified.TokenHash.AsSpan()); }
            finally { CryptographicOperations.ZeroMemory(bytes); if (hash is not null) CryptographicOperations.ZeroMemory(hash); }
            if (!valid) return false;
            return Interlocked.CompareExchange(ref state,2,1)==1 && held.IsFresh;
        }
        finally { if (!valid) Interlocked.CompareExchange(ref state,3,1); }
    }

    public void Dispose() { Interlocked.Exchange(ref state,3); Interlocked.Exchange(ref payload,null)?.Dispose(); }
    public override string ToString() => nameof(IntegrationIntrospectionEvidence);
}
