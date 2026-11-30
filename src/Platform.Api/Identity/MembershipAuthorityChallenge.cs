using System.Security.Cryptography;

namespace Platform.Api.Identity;

// Per-request authentication challenge only. Loss of the issuer process invalidates it.
internal sealed class MembershipAuthorityChallenge
{
    private readonly byte[] nonce = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] peer;
    private readonly byte[] operation;
    private readonly MembershipAuthorityUser user;
    private readonly DateTimeOffset deadline;
    private int consumed;

    internal MembershipAuthorityChallenge(MembershipAuthorityUser user, byte[] peer, byte[] operation, DateTimeOffset peerExpires)
    {
        if (peer.Length != 32 || operation.Length != 32) throw new ArgumentException();
        this.user=user;
        this.peer=peer.ToArray();
        this.operation=operation.ToArray();
        deadline=new[]{DateTimeOffset.UtcNow.AddSeconds(10),user.ExpiresAt,peerExpires}.Min();
    }

    internal DateTimeOffset ValidUntil => deadline;
    internal string Challenge => Convert.ToHexString(nonce);

    internal bool Consume(string candidate, MembershipAuthorityUser current, byte[] currentPeer, byte[] requestDigest)
    {
        Span<byte> presented=stackalloc byte[32];
        return candidate.Length==64 && Convert.FromHexString(candidate,presented,out _,out var written)==System.Buffers.OperationStatus.Done && written==32 &&
            CryptographicOperations.FixedTimeEquals(presented,nonce) && current==user &&
            CryptographicOperations.FixedTimeEquals(currentPeer,peer) && CryptographicOperations.FixedTimeEquals(requestDigest,operation) &&
            DateTimeOffset.UtcNow<deadline && Interlocked.CompareExchange(ref consumed,1,0)==0;
    }
}
