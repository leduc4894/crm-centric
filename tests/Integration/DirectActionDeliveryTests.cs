using System.Text;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectActionDeliveryTests
{
    private static readonly byte[] Schema = "{\"type\":\"object\",\"required\":[\"ok\"],\"properties\":{\"ok\":{\"const\":true}}}"u8.ToArray();

    [Fact]
    public void Accepted202RequiresDurableReceiptContract()
    {
        Assert.Equal("outcome_unknown", DirectActionOutcome.Classify(202, "synchronous_effect", Schema, "{\"ok\":true}"u8.ToArray(), priorPotentiallySent: false));
    }

    [Fact]
    public void MalformedSuccessIsUnknownNotBlindRetry()
    {
        Assert.Equal("outcome_unknown", DirectActionOutcome.Classify(200, "synchronous_effect", Schema, "{\"ok\":false}"u8.ToArray(), priorPotentiallySent: false));
        Assert.Equal("outcome_unknown", DirectActionOutcome.Classify(200, "unverified", Schema, "{\"ok\":true}"u8.ToArray(), priorPotentiallySent: false));
        Assert.Equal("succeeded", DirectActionOutcome.Classify(201, "synchronous_effect", Schema, "{\"ok\":true}"u8.ToArray(), priorPotentiallySent: false));
    }

    [Fact]
    public void Unverified5xxAfterSendIsUnknown()
    {
        Assert.Equal("outcome_unknown", DirectActionOutcome.Classify(503, "unverified", Schema, "{}"u8.ToArray(), priorPotentiallySent: false));
        Assert.Equal("terminal_failed", DirectActionOutcome.Classify(400, "unverified", Schema, "{}"u8.ToArray(), priorPotentiallySent: false));
    }
    [Fact]
    public void PriorPotentialSendMakesDuplicateOrOther4xxUnknown()
    {
        Assert.Equal("outcome_unknown", DirectActionOutcome.Classify(409, "synchronous_effect", Schema, "{}"u8.ToArray(), priorPotentiallySent: true));
        Assert.Equal("outcome_unknown", DirectActionOutcome.Classify(400, "unverified", Schema, "{}"u8.ToArray(), priorPotentiallySent: true));
        Assert.Equal("terminal_failed", DirectActionOutcome.Classify(400, "unverified", Schema, "{}"u8.ToArray(), priorPotentiallySent: false));
    }
    [Fact]
    public void PermanentRetryDelayIsIndependentOfWorkerWallClock()
    {
        Assert.Equal(TimeSpan.FromSeconds(1),DirectActionOutcome.PermanentRetryDelay(503,1,1,null));
        Assert.Equal(TimeSpan.FromSeconds(300),DirectActionOutcome.PermanentRetryDelay(429,1,0,TimeSpan.FromHours(1)));
        Assert.Null(DirectActionOutcome.PermanentRetryDelay(503,5,0,null));
        Assert.Null(DirectActionOutcome.PermanentRetryDelay(409,1,0,null));
    }
    [Fact]
    public void RetryLimitBackoffAndRetryAfterAreBounded()
    {
        var start = DateTimeOffset.Parse("2026-12-04T00:00:00Z");
        Assert.Null(DirectActionOutcome.RetryDelay("unverified", 503, 1, start, start.AddSeconds(1), 86400, 1, null));
        Assert.Null(DirectActionOutcome.RetryDelay("receiver_idempotent", 503, 5, start, start.AddSeconds(1), 86400, 1, null));
        Assert.Equal(TimeSpan.FromSeconds(1), DirectActionOutcome.RetryDelay("receiver_idempotent", 503, 1, start, start.AddSeconds(1), 86400, 1, null));
        Assert.Equal(TimeSpan.FromSeconds(300), DirectActionOutcome.RetryDelay("receiver_idempotent", 429, 1, start, start.AddSeconds(1), 86400, 0, TimeSpan.FromHours(1)));
        Assert.Null(DirectActionOutcome.RetryDelay("receiver_idempotent", 503, 1, start, start.AddHours(24).AddSeconds(-5), 86400, 0, null));
    }
}
