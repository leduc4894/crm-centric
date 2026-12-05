using Microsoft.AspNetCore.Http;
using Integration.Fixtures;
using Xunit;

namespace Integration;

public sealed class OutboundFixtureTlsRegressionTests
{
    [Fact]
    public async Task Separate_trusted_issuers_are_both_reachable()
    {
        await using var receiver = new ManifestHttpsFixture(async ctx => await ctx.Response.WriteAsync("{}"));
        await using var issuer = new ManifestHttpsFixture(async ctx => await ctx.Response.WriteAsync("{}"), "issuer.example.net");
        await receiver.StartAsync(); await issuer.StartAsync();
        var policy = receiver.PolicyWith(issuer);
        var issuerOrigin = new Uri("https://issuer.example.net");
        var receiverOrigin = new Uri("https://demo.example.net");
        Assert.NotEmpty(await policy.FetchDiscoveryAsync(new Uri(issuerOrigin, "/test"), [issuerOrigin], 100, default));
        Assert.NotEmpty(await policy.FetchDiscoveryAsync(new Uri(receiverOrigin, "/test"), [receiverOrigin], 100, default));
    }
}
