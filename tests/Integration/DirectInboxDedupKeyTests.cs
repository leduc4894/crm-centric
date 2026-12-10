using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectInboxDedupKeyTests
{
    [Fact]
    public void Canonical_tuple_is_unambiguous_and_tenant_scoped()
    {
        var key = Enumerable.Repeat((byte)7, 32).ToArray();
        var tenant = Guid.NewGuid(); var connection = Guid.NewGuid();
        var first = DirectInboxDedupKey.Compute(key, tenant, connection, "ab", "c");
        Assert.Equal(first, DirectInboxDedupKey.Compute(key, tenant, connection, "ab", "c"));
        Assert.NotEqual(first, DirectInboxDedupKey.Compute(key, tenant, connection, "a", "bc"));
        Assert.NotEqual(first, DirectInboxDedupKey.Compute(key, Guid.NewGuid(), connection, "ab", "c"));
        Assert.NotEqual(first, DirectInboxDedupKey.Compute(key, tenant, Guid.NewGuid(), "ab", "c"));
        Assert.Equal(32, first.Length);
    }

    [Fact]
    public void Dedup_key_missing_or_short_fails_closed()
    {
        Assert.Throws<ArgumentException>(() => DirectInboxDedupKey.Compute(Array.Empty<byte>(), Guid.NewGuid(), Guid.NewGuid(), "s", "i"));
        Assert.Throws<ArgumentException>(() => DirectInboxDedupKey.Compute(new byte[31], Guid.NewGuid(), Guid.NewGuid(), "s", "i"));
    }

    [Fact]
    public void Dedup_restart_preserves_identity_with_same_key()
    {
        var key = Enumerable.Repeat((byte)9, 32).ToArray(); var tenant = Guid.NewGuid(); var connection = Guid.NewGuid();
        var before = DirectInboxDedupKey.Compute(key, tenant, connection, "urn:synthetic", "id-1");
        var restored = DirectInboxDedupKey.Compute(key.ToArray(), tenant, connection, "urn:synthetic", "id-1");
        Assert.Equal(before, restored);
        Assert.NotEqual(before, DirectInboxDedupKey.Compute(Enumerable.Repeat((byte)10, 32).ToArray(), tenant, connection, "urn:synthetic", "id-1"));
    }
    [Fact]
    public void Dedup_key_missing_or_changed_fails_closed()
    {
        var key = Enumerable.Repeat((byte)11, 32).ToArray();
        var changed = Enumerable.Repeat((byte)12, 32).ToArray();
        var fingerprint = DirectInboxDedupKey.Fingerprint(key);
        Assert.True(DirectInboxDedupKey.MatchesFingerprint(key, fingerprint));
        Assert.False(DirectInboxDedupKey.MatchesFingerprint(changed, fingerprint));
        Assert.False(DirectInboxDedupKey.MatchesFingerprint(Array.Empty<byte>(), fingerprint));
        Assert.False(DirectInboxDedupKey.MatchesFingerprint(key, Array.Empty<byte>()));
    }
    [Fact]
    public void Canonical_encoding_has_stable_synthetic_vector()
    {
        var key = Enumerable.Repeat((byte)7, 32).ToArray();
        var actual = DirectInboxDedupKey.Compute(key,
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"), "urn:synthetic", "event-1");
        Assert.Equal("C9423ABD0AD8F6698F31DDE2AF7CF2F3924FD0329D6E41E0C963D9861B189E1A", Convert.ToHexString(actual));
    }
}
