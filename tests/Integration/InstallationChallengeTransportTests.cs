using System.Net;
using System.Text;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.AspNetCore.Http;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class InstallationChallengeTransportTests
{
    private static readonly InstallationChallenge Challenge = new(
        Guid.Parse("00000000-0000-4000-8000-000000000001"), Guid.Parse("00000000-0000-4000-8000-000000000002"),
        Guid.Parse("00000000-0000-4000-8000-000000000003"), "/modules/demo.module/installations/00000000-0000-4000-8000-000000000002",
        "demo-key", "https://demo.example.net", new string('0', 64), new string('1', 64), 1700000000, 1700000300);

    [Theory]
    [InlineData("ok", null)]
    [InlineData("redirect", "CHALLENGE_ENDPOINT_REJECTED")]
    [InlineData("compressed", "CHALLENGE_RESPONSE_INVALID")]
    [InlineData("extraMediaParameter", "CHALLENGE_RESPONSE_INVALID")]
    [InlineData("timeout", "CHALLENGE_RETRY_PENDING")]
    [InlineData("oversized", "CHALLENGE_RESPONSE_INVALID")]
    [InlineData("rate", "CHALLENGE_RETRY_PENDING")]
    [InlineData("badAddress", "ENDPOINT_ADDRESS_DENIED")]
    [InlineData("badCertificate", "INSTALLATION_TLS_CERTIFICATE_INVALID")]
    public async Task Posts_only_to_the_pinned_root_and_bounds_peer_responses(string scenario, string? expected)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var challenge = Challenge with { IssuedAt = now, ExpiresAt = now + 300 };
        await using var remote = new ManifestHttpsFixture(async ctx =>
        {
            Assert.Equal("POST", ctx.Request.Method);
            Assert.Equal("/.well-known/crm-installation-challenge/v1", ctx.Request.Path.Value);
            Assert.Equal("application/json", ctx.Request.ContentType);
            Assert.False(ctx.Request.Headers.ContainsKey("Authorization"));
            using var json = await JsonDocument.ParseAsync(ctx.Request.Body);
            Assert.Equal(10, json.RootElement.EnumerateObject().Count());
            Assert.Equal(challenge.IssuedAt, json.RootElement.GetProperty("issuedAt").GetInt64());
            Assert.Equal(Challenge.Nonce, json.RootElement.GetProperty("nonce").GetString());
            if (scenario == "redirect") { ctx.Response.Redirect("https://elsewhere.example/"); return; }
            if (scenario == "rate") { ctx.Response.StatusCode = 429; ctx.Response.Headers.RetryAfter = "12"; return; }
            if (scenario == "timeout") { await Task.Delay(TimeSpan.FromSeconds(12), ctx.RequestAborted); return; }
            ctx.Response.ContentType = scenario == "extraMediaParameter" ? "application/json; other=unused" : "application/json";
            if (scenario == "compressed") ctx.Response.Headers.ContentEncoding = "gzip";
            await ctx.Response.WriteAsync(scenario == "oversized" ? new string('x', 4097) : "{}");
        });
        await remote.StartAsync();
        var policy = remote.Policy(scenario == "badAddress" ? _ => [IPAddress.Loopback] : null, useSystemTrust: scenario == "badCertificate",
            privateOrigin: scenario is "redirect" or "badCertificate");
        var result = await policy.PostChallengeAsync(challenge, default);
        Assert.Equal(expected, result.Reason);
        Assert.Equal(scenario == "badAddress" ? 0 : 1, remote.Dials);
        Assert.Equal(scenario is "badAddress" or "badCertificate" ? 0 : 1, remote.Requests);
        if (scenario == "rate") Assert.Equal(TimeSpan.FromSeconds(12), result.RetryAfter);
        if (scenario == "ok") Assert.Equal("{}", Encoding.UTF8.GetString(result.Body));
        else Assert.Empty(result.Body);
    }
}
