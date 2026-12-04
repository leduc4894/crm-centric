using System.Text;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectEventEnvelopeTests
{
    [Fact]
    public void Matching_id_and_valid_envelope_are_accepted()
    {
        var body = Encoding.UTF8.GetBytes("{\"specversion\":\"1.0\",\"id\":\"evt-1\",\"source\":\"lms\",\"type\":\"registered\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{\"email\":\"person@example.test\"}}");
        Assert.True(DirectEventEnvelope.TryParse(body, "evt-1", out var result));
        Assert.Equal("lms", result!.Source);
        Assert.Equal("registered", result.Type);
    }

    [Theory]
    [InlineData("2026-12-01t12:00:00z")]
    [InlineData("2026-12-01T12:00:00z")]
    [InlineData("2026-12-01t12:00:00Z")]
    [InlineData("2026-12-01T12:00:00+23:59")]
    [InlineData("2026-12-01T12:00:00.123456789Z")]
    [InlineData("1990-12-31T23:59:60Z")]
    [InlineData("1990-12-31T15:59:60-08:00")]
    [InlineData("1991-01-01T00:59:60+01:00")]
    [InlineData("2016-12-31T23:59:60Z")]
    [InlineData("2017-01-01T00:59:60+01:00")]
    public void Valid_rfc3339_timestamps_are_accepted(string time)
    {
        var body = Encoding.UTF8.GetBytes($"{{\"specversion\":\"1.0\",\"id\":\"evt-1\",\"source\":\"lms\",\"type\":\"registered\",\"time\":\"{time}\",\"data\":{{}}}}");
        Assert.True(DirectEventEnvelope.TryParse(body, "evt-1", out _));
    }

    [Theory]
    [InlineData("2026-02-30T12:00:00Z")]
    [InlineData("2026-12-01T24:00:00Z")]
    [InlineData("2026-12-01T12:60:00Z")]
    [InlineData("2026-12-01T12:00:00+24:00")]
    [InlineData("1990-12-30T23:59:60Z")]
    [InlineData("1990-12-31T23:58:60Z")]
    [InlineData("2014-12-31T23:59:60Z")]
    [InlineData("2017-12-31T23:59:60Z")]
    public void Invalid_rfc3339_calendar_or_offset_is_rejected(string time)
    {
        var body = Encoding.UTF8.GetBytes($"{{\"specversion\":\"1.0\",\"id\":\"evt-1\",\"source\":\"lms\",\"type\":\"registered\",\"time\":\"{time}\",\"data\":{{}}}}");
        Assert.False(DirectEventEnvelope.TryParse(body, "evt-1", out _));
    }

    [Theory]
    [InlineData("{\"specversion\":\"1.0\",\"id\":\"evt-1\",\"source\":\"lms\",\"type\":\"registered\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{\"email\":\"a\",\"email\":\"b\"}}", "evt-1")]
    [InlineData("{\"specversion\":\"1.0\",\"id\":\"evt-1\",\"source\":\"lms\",\"type\":\"registered\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{}}", "different")]
    [InlineData("{\"specversion\":\"1.0\",\"id\":\"evt-1\",\"source\":\"lms\",\"type\":\"registered\",\"time\":\"bad\",\"data\":{}}", "evt-1")]
    [InlineData("{\"specversion\":\"1.0\",\"id\":\"evt-1\",\"source\":\"lms\",\"type\":\"registered\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{},\"extra\":1}", "evt-1")]
    public void Invalid_envelopes_and_duplicate_properties_are_rejected(string json, string headerId)
    {
        Assert.False(DirectEventEnvelope.TryParse(Encoding.UTF8.GetBytes(json), headerId, out _));
    }
}
