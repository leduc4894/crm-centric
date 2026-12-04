using System.Net;
using Integration.Fixtures;
using Microsoft.AspNetCore.Http;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectProbeTransportTests
{
    private static Task Probe(EndpointPolicy policy, Uri target, Uri[] origins, byte[] key)
        => policy.ProbeReadOnlyAsync(target,origins,key,CancellationToken.None);
    [Fact]
    public async Task FixedReadOnlyProbeSendsKeyOnlyToApprovedHttpsOrigin()
    {
        string? header=null,method=null,path=null;
        await using var server=new ManifestHttpsFixture(ctx =>
        {
            header=ctx.Request.Headers["X-API-Key"].ToString(); method=ctx.Request.Method; path=ctx.Request.Path;
            return ctx.Response.WriteAsync("ok");
        });
        await server.StartAsync();
        await Probe(server.Policy(),ManifestHttpsFixture.Source,[ManifestHttpsFixture.Source],"fixture-key"u8.ToArray());
        Assert.Equal("GET",method); Assert.Equal("/manifest",path); Assert.Equal("fixture-key",header); Assert.Equal(1,server.Requests);
    }

    [Fact]
    public async Task RejectsMixedDnsBeforeSendingCredential()
    {
        await using var server=new ManifestHttpsFixture(_=>Task.CompletedTask); await server.StartAsync();
        await Assert.ThrowsAsync<HttpRequestException>(()=>Probe(server.Policy(_=>[IPAddress.Parse("8.8.8.8"),IPAddress.Loopback]),
            ManifestHttpsFixture.Source,[ManifestHttpsFixture.Source],"fixture-key"u8.ToArray()));
        Assert.Equal(0,server.Dials); Assert.Equal(0,server.Requests);
    }

    [Fact]
    public async Task RejectsUnapprovedOriginBeforeDialAndUntrustedTlsBeforeRequest()
    {
        await using var server=new ManifestHttpsFixture(_=>Task.CompletedTask); await server.StartAsync();
        await Assert.ThrowsAsync<HttpRequestException>(()=>Probe(server.Policy(),ManifestHttpsFixture.Source,[new Uri("https://other.example.net")],"fixture-key"u8.ToArray()));
        Assert.Equal(0,server.Dials); Assert.Equal(0,server.Requests);
        await Assert.ThrowsAsync<HttpRequestException>(()=>Probe(server.Policy(useSystemTrust:true),ManifestHttpsFixture.Source,[ManifestHttpsFixture.Source],"fixture-key"u8.ToArray()));
        Assert.Equal(1,server.Dials); Assert.Equal(0,server.Requests);
    }

    [Fact]
    public async Task PrivateAddressRequiresExplicitOriginBoundOperatorAllowlist()
    {
        await using var server=new ManifestHttpsFixture(ctx=>ctx.Response.WriteAsync("ok")); await server.StartAsync();
        await Assert.ThrowsAsync<HttpRequestException>(()=>Probe(server.Policy(_=>[IPAddress.Parse("10.40.8.7")]),ManifestHttpsFixture.Source,[ManifestHttpsFixture.Source],"fixture-key"u8.ToArray()));
        Assert.Equal(0,server.Dials); Assert.Equal(0,server.Requests);
        await Probe(server.Policy(privateOrigin:true),ManifestHttpsFixture.Source,[ManifestHttpsFixture.Source],"fixture-key"u8.ToArray());
        Assert.Equal(1,server.Dials); Assert.Equal(1,server.Requests);
    }

    [Fact]
    public async Task ProbeDeadlineIncludesResponseBody()
    {
        await using var server=new ManifestHttpsFixture(async ctx=>
        {
            await ctx.Response.StartAsync();
            await Task.Delay(TimeSpan.FromSeconds(10),ctx.RequestAborted);
        });
        await server.StartAsync();
        var started=System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Probe(server.Policy(),ManifestHttpsFixture.Source,[ManifestHttpsFixture.Source],"fixture-key"u8.ToArray()));
        Assert.InRange(started.Elapsed,TimeSpan.FromSeconds(4),TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task TruncatedHttpsBodyReturnsSanitizedTransportFailure()
    {
        await using var server=new ManifestHttpsFixture(async ctx=>
        {
            ctx.Response.ContentLength=128;
            await ctx.Response.WriteAsync("partial");
            await ctx.Response.Body.FlushAsync();
            ctx.Abort();
        });
        await server.StartAsync();
        var error=await Assert.ThrowsAsync<HttpRequestException>(()=>Probe(server.Policy(),ManifestHttpsFixture.Source,[ManifestHttpsFixture.Source],"fixture-key"u8.ToArray()));
        Assert.Equal("DIRECT_PROBE_RESPONSE_INTERRUPTED",error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(1,server.Requests);
    }

    [Fact]
    public async Task AbortedBeforeResponseHeadersReturnsSanitizedTransportFailure()
    {
        await using var server = new ManifestHttpsFixture(ctx => { ctx.Abort(); return Task.CompletedTask; });
        await server.StartAsync();
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Probe(server.Policy(), ManifestHttpsFixture.Source, [ManifestHttpsFixture.Source], "fixture-key"u8.ToArray()));
        Assert.Equal("DIRECT_PROBE_RESPONSE_INTERRUPTED", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task CallerCancellationRemainsCancellationDuringHttpsBody()
    {
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server=new ManifestHttpsFixture(async ctx=>
        {
            await ctx.Response.StartAsync(); started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10),ctx.RequestAborted);
        });
        await server.StartAsync();
        using var cancellation=new CancellationTokenSource();
        var operation=server.Policy().ProbeReadOnlyAsync(ManifestHttpsFixture.Source,[ManifestHttpsFixture.Source],"fixture-key"u8.ToArray(),cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>operation);
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task RejectsRedirectsAndOversizedResponses(bool redirect)
    {
        await using var server=new ManifestHttpsFixture(ctx =>
        {
            if (redirect) { ctx.Response.Redirect("/other"); return Task.CompletedTask; }
            return ctx.Response.WriteAsync(new string('x',16385));
        });
        await server.StartAsync();
        await Assert.ThrowsAsync<HttpRequestException>(()=>Probe(server.Policy(),ManifestHttpsFixture.Source,[ManifestHttpsFixture.Source],"fixture-key"u8.ToArray()));
        Assert.Equal(1,server.Requests);
    }
}
