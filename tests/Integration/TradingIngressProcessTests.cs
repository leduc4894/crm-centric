using Integration.Fixtures;
using Xunit;

namespace Integration;

public sealed class TradingIngressProcessTests
{
    [Fact]
    public async Task TradingProcessAcceptedRetryHasSingleDurableInbox()
    {
        await using var harness = new TradingIngressHarness();
        await harness.StartAsync();
        var receipts = await harness.SendAndRetryAsync();
        Assert.Equal("accepted", receipts.FirstStatus);
        Assert.Equal("duplicate", receipts.RetryStatus);
        Assert.Equal(receipts.FirstId, receipts.RetryId);
        Assert.Equal(1, await harness.InboxCountAsync());
    }
}
