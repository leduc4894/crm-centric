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
    [Fact]
    public async Task ConcurrentTradingRetriesHaveOneDurableInbox()
    {
        await using var harness = new TradingIngressHarness(dropFirstAck:false);
        await harness.StartAsync();
        var receipts=await harness.SendConcurrentAsync();
        Assert.Equal(100,receipts.Count);
        Assert.Single(receipts, r => r.Status == "accepted");
        Assert.Equal(99,receipts.Count(r => r.Status == "duplicate"));
        Assert.Single(receipts.Select(r => r.Id).Distinct());
        Assert.Equal(1,await harness.InboxCountAsync());
        var review=await harness.ReviewAndAttachAsync(receipts[0].Id);
        Assert.Equal("CONTACT_UNKNOWN",review.ProjectionReason);
        Assert.Equal(1,review.TimelineCount);
    }
    [Fact]
    public async Task TradingReviewDoesNotSelectForeignContactAndAttachesOnce()
    {
        await using var harness=new TradingIngressHarness();
        await harness.StartAsync();
        var receipts=await harness.SendAndRetryAsync();
        var result=await harness.ReviewAndAttachAsync(receipts.FirstId);
        Assert.Equal("CONTACT_UNKNOWN",result.ProjectionReason);
        Assert.Equal(412,result.StaleStatus);
        Assert.Equal(200,result.AttachStatus);
        Assert.Equal(200,result.ReplayStatus);
        Assert.Equal(1,result.TimelineCount);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevokedKeyOrDisabledConnectionCannotAcknowledge(bool revokeKey)
    {
        await using var harness=new TradingIngressHarness(dropFirstAck:false);
        await harness.StartAsync();
        var status=await harness.SendAfterFenceAsync(revokeKey);
        Assert.Equal("stopped",status);
        Assert.Equal(0,await harness.InboxCountAsync());
    }
    [Fact]
    public async Task TradingCatalogCreatedByAuthorizedOperator()
    {
        await using var harness=new TradingIngressHarness(dropFirstAck:false);
        await harness.StartAsync();
        Assert.Equal(1,await harness.CatalogAuditCountAsync());
    }
}
