using System.Text;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectEventSignatureTests
{
    private const string Connection = "01234567-89ab-cdef-0123-456789abcdef";
    private const string Signature = "v1=433fb927c95331e03de7cf9e93a84dd3bebd502785f0ec699ba377bc70dbb770";
    private static readonly byte[] TestKey = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void Known_signature_binds_raw_body_and_all_headers()
    {
        Assert.True(Verify("1700000000", "evt-1", "1", Signature, "{}", 1700000000));
        Assert.False(Verify("1700000000", "evt-1", "1", Signature, "{ }", 1700000000));
        Assert.False(Verify("1700000000", "evt-2", "1", Signature, "{}", 1700000000));
        Assert.False(Verify("1700000000", "evt-1", "2", Signature, "{}", 1700000000));
        Assert.False(Verify("1700000000", "evt-1", "1", Signature.ToUpperInvariant(), "{}", 1700000000));
    }

    [Fact]
    public void Timestamp_window_is_inclusive_and_input_is_canonical()
    {
        Assert.True(Verify("1700000000", "evt-1", "1", Signature, "{}", 1699999700));
        Assert.True(Verify("1700000000", "evt-1", "1", Signature, "{}", 1700000300));
        Assert.False(Verify("1700000000", "evt-1", "1", Signature, "{}", 1699999699));
        Assert.False(Verify("1700000000", "evt-1", "1", Signature, "{}", 1700000301));
        Assert.False(Verify("01700000000", "evt-1", "1", Signature, "{}", 1700000000));
        Assert.False(Verify("1700000000", "evt-1\n", "1", Signature, "{}", 1700000000));
        Assert.False(Verify("1700000000", "evt-1", "01", Signature, "{}", 1700000000));
    }

    private static bool Verify(string timestamp, string id, string version, string signature, string body, long now) =>
        DirectEventSignature.Verify(TestKey, Connection, "key_1", timestamp, id, version, signature, Encoding.UTF8.GetBytes(body), now);
}
