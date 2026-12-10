using System.Text;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectEventRequestTests
{
    private const string Signature = "v1=433fb927c95331e03de7cf9e93a84dd3bebd502785f0ec699ba377bc70dbb770";
    private static readonly byte[] Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    private static Dictionary<string, string[]> Headers() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["X-Connection-Id"] = ["01234567-89ab-cdef-0123-456789abcdef"],
        ["X-Webhook-Key-Id"] = ["key_1"], ["X-Event-Timestamp"] = ["1700000000"],
        ["X-Event-Id"] = ["evt-1"], ["X-Event-Schema-Version"] = ["1"], ["X-Event-Signature"] = [Signature]
    };

    [Fact]
    public void Accepts_exact_signed_request_and_rejects_changed_target()
    {
        var headers = Headers();
        Assert.True(DirectEventRequest.Verify("POST", "/api/v1/integrations/direct-events", "application/cloudevents+json", null, headers, "{}"u8.ToArray(), Key, 1700000000));
        foreach (var target in new[] { "/api/v1/integrations/direct-events?x=1", "/api/v1/integrations/%64irect-events", "/api/v1/integrations/direct-events/" })
            Assert.False(DirectEventRequest.Verify("POST", target, "application/cloudevents+json", null, headers, "{}"u8.ToArray(), Key, 1700000000));
        Assert.False(DirectEventRequest.Verify("GET", "/api/v1/integrations/direct-events", "application/cloudevents+json", null, headers, "{}"u8.ToArray(), Key, 1700000000));
    }

    [Fact]
    public void Rejects_duplicate_headers_compression_or_wrong_content_type()
    {
        var headers = Headers();
        headers["X-Event-Id"] = ["evt-1", "evt-1"];
        Assert.False(DirectEventRequest.Verify("POST", "/api/v1/integrations/direct-events", "application/cloudevents+json", null, headers, "{}"u8.ToArray(), Key, 1700000000));
        headers = Headers();
        Assert.False(DirectEventRequest.Verify("POST", "/api/v1/integrations/direct-events", "application/json", null, headers, "{}"u8.ToArray(), Key, 1700000000));
        Assert.False(DirectEventRequest.Verify("POST", "/api/v1/integrations/direct-events", "application/cloudevents+json", "gzip", headers, "{}"u8.ToArray(), Key, 1700000000));
    }
}
