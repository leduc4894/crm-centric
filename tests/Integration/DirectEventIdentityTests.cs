using System.Text;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectEventIdentityTests
{
    [Fact]
    public void Duplicate_identity_does_not_require_current_envelope_validation()
    {
        var body = Encoding.UTF8.GetBytes("{\"id\":\"evt-1\",\"source\":\"lms\",\"type\":3,\"data\":null}");
        Assert.True(DirectEventIdentity.TryParse(body, "evt-1", out var identity));
        Assert.Equal("lms", identity!.Source);
        Assert.Equal("evt-1", identity.Id);
        Assert.False(DirectEventEnvelope.TryParse(body, "evt-1", out _));
    }

    [Theory]
    [InlineData("{\"id\":\"evt-1\",\"source\":\"lms\",\"data\":{\"x\":1,\"x\":2}}", "evt-1")]
    [InlineData("{\"id\":\"evt-1\",\"id\":\"evt-1\",\"source\":\"lms\"}", "evt-1")]
    [InlineData("{\"id\":\"evt-1\",\"source\":\"lms\"}", "different")]
    [InlineData("{\"id\":\"evt-1\",\"source\":\"\"}", "evt-1")]
    [InlineData("{\"id\":\"bad\\n\",\"source\":\"lms\"}", "bad\n")]
    [InlineData("{\"id\":\"evt-1\",\"source\":3}", "evt-1")]
    [InlineData("{\"id\":\"evt-1\",\"source\":\"\\ud800\"}", "evt-1")]
    [InlineData("{\"id\":\"\\ud800\",\"source\":\"lms\"}", "evt-1")]
    [InlineData("[]", "evt-1")]
    public void Invalid_identity_or_duplicate_properties_are_rejected(string json, string headerId)
    {
        Assert.False(DirectEventIdentity.TryParse(Encoding.UTF8.GetBytes(json), headerId, out _));
    }
}
