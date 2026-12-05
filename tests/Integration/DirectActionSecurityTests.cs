using System.Net;
using Integration.Fixtures;
using Microsoft.AspNetCore.Http;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectActionSecurityTests
{
    private static Task<DirectActionHttpResponse> Send(EndpointPolicy policy, byte[] body, byte[] key, Guid action, CancellationToken ct = default, bool idempotent = true)
        => policy.SendDirectActionAsync(new Uri("https://demo.example.net"), "POST", "/manifest", body, key, action, idempotent, ct);

    [Fact]
    public async Task RetryAfterIsBoundedFromReceiverHeader()
    {
        await using var server=new ManifestHttpsFixture(async ctx=>{ctx.Response.StatusCode=429;ctx.Response.Headers.RetryAfter="999";await ctx.Response.WriteAsync("{}");});await server.StartAsync();
        var response=await Send(server.Policy(),"{}"u8.ToArray(),"fixture-key"u8.ToArray(),Guid.NewGuid());
        Assert.Equal(429,response.StatusCode);Assert.Equal(TimeSpan.FromSeconds(300),response.RetryAfter);
    }

    [Fact]
    public async Task ExpiredRetryWindowBeforeSocketSendsNothing()
    {
        await using var server=new ManifestHttpsFixture(ctx=>ctx.Response.WriteAsync("{}"));await server.StartAsync();
        async Task Delay(CancellationToken ct) => await Task.Delay(TimeSpan.FromSeconds(2),ct);
        var policy=server.Policy(beforeDial:Delay);
        await Assert.ThrowsAsync<HttpRequestException>(()=>policy.SendDirectActionAsync(new Uri("https://demo.example.net"),"POST","/manifest","{}"u8.ToArray(),"fixture-key"u8.ToArray(),Guid.NewGuid(),true,default,DateTimeOffset.UtcNow.AddSeconds(1)));
        Assert.Equal(0,server.Requests);
    }

    [Fact]
    public async Task FixedActionSendsOnlyApprovedRequest()
    {
        string? method = null, path = null, key = null, id = null, body = null;
        await using var server = new ManifestHttpsFixture(async ctx =>
        {
            method=ctx.Request.Method; path=ctx.Request.Path; key=ctx.Request.Headers["X-API-Key"];
            id=ctx.Request.Headers["Idempotency-Key"]; body=await new StreamReader(ctx.Request.Body).ReadToEndAsync();
            await ctx.Response.WriteAsync("{}");
        });
        await server.StartAsync(); var action=Guid.NewGuid();
        var response=await Send(server.Policy(),"{}"u8.ToArray(),"fixture-key"u8.ToArray(),action);
        Assert.Equal(200,response.StatusCode); Assert.Equal("{}",System.Text.Encoding.UTF8.GetString(response.Body));
        Assert.Equal("POST",method); Assert.Equal("/manifest",path); Assert.Equal("fixture-key",key);
        Assert.Equal(action.ToString(),id); Assert.Equal("{}",body); Assert.Equal(1,server.Requests);
    }

    [Fact]
    public async Task UnverifiedReceiverDoesNotReceiveIdempotencyHeader()
    {
        bool hasKey=true;
        await using var server=new ManifestHttpsFixture(ctx=>{hasKey=ctx.Request.Headers.ContainsKey("Idempotency-Key");return ctx.Response.WriteAsync("{}");});
        await server.StartAsync();await Send(server.Policy(),"{}"u8.ToArray(),"key"u8.ToArray(),Guid.NewGuid(),idempotent:false);
        Assert.False(hasKey);Assert.Equal(1,server.Requests);
    }

    [Fact]
    public async Task BasePathAndCatalogPathAreJoinedWithoutTraversal()
    {
        string? actual=null;
        await using var server=new ManifestHttpsFixture(ctx => { actual=ctx.Request.Path; return ctx.Response.WriteAsync("{}"); });
        await server.StartAsync();
        await server.Policy().SendDirectActionAsync(new Uri("https://demo.example.net/api/v1/"),"POST","/manifest","{}"u8.ToArray(),"key"u8.ToArray(),Guid.NewGuid(),true,default);
        Assert.Equal("/api/v1/manifest",actual);
        foreach(var unsafeBase in new[]{"https://demo.example.net/api/%2e%2e/", "https://demo.example.net/api/../", "https://demo.example.net/api//v1"})
            await Assert.ThrowsAsync<HttpRequestException>(()=>server.Policy().SendDirectActionAsync(new Uri(unsafeBase),"POST","/manifest","{}"u8.ToArray(),"key"u8.ToArray(),Guid.NewGuid(),true,default));
        Assert.Equal(1,server.Requests);
    }

    [Fact]
    public async Task MixedDnsPrivateMetadataAndRedirectAreRejected()
    {
        await using var server=new ManifestHttpsFixture(ctx => { ctx.Response.Redirect("https://other.example.net/"); return Task.CompletedTask; });
        await server.StartAsync();
        foreach(var blocked in new[]{IPAddress.Loopback,IPAddress.Parse("169.254.169.254"),IPAddress.Parse("10.0.0.1")})
        {
            await Assert.ThrowsAsync<HttpRequestException>(()=>Send(server.Policy(_=>[IPAddress.Parse("8.8.8.8"),blocked]),"{}"u8.ToArray(),"key"u8.ToArray(),Guid.NewGuid()));
            Assert.Equal(0,server.Dials); Assert.Equal(0,server.Requests);
        }
        var error=await Assert.ThrowsAsync<HttpRequestException>(()=>Send(server.Policy(),"{}"u8.ToArray(),"key"u8.ToArray(),Guid.NewGuid()));
        Assert.Equal("DIRECT_ACTION_REDIRECT_DENIED",error.Message); Assert.Equal(1,server.Requests);
    }

    [Fact]
    public async Task TlsHostnameMismatchRejected()
    {
        await using var server=new ManifestHttpsFixture(_=>Task.CompletedTask,"wrong.example.net"); await server.StartAsync();
        await Assert.ThrowsAsync<HttpRequestException>(()=>Send(server.Policy(),"{}"u8.ToArray(),"key"u8.ToArray(),Guid.NewGuid()));
        Assert.Equal(0,server.Requests);
    }

    [Fact]
    public async Task RequestAndResponseSizesAreBounded()
    {
        await using var server=new ManifestHttpsFixture(ctx=>ctx.Response.WriteAsync(new string('x',256*1024+1))); await server.StartAsync();
        await Assert.ThrowsAsync<HttpRequestException>(()=>Send(server.Policy(),new byte[256*1024+1],"key"u8.ToArray(),Guid.NewGuid()));
        Assert.Equal(0,server.Dials);
        var error=await Assert.ThrowsAsync<HttpRequestException>(()=>Send(server.Policy(),"{}"u8.ToArray(),"key"u8.ToArray(),Guid.NewGuid()));
        Assert.Equal("DIRECT_ACTION_RESPONSE_TOO_LARGE",error.Message); Assert.Equal(1,server.Requests);
    }
    [Fact]
    public async Task ResponseSizeAndTimeoutAreBounded()
    {
        await using var server=new ManifestHttpsFixture(async ctx=>{
            ctx.Response.Headers.Append("X-Synthetic",new string('h',17*1024));
            await ctx.Response.WriteAsync("ignored");
        });
        await server.StartAsync();
        var error=await Assert.ThrowsAsync<HttpRequestException>(()=>Send(server.Policy(),"{}"u8.ToArray(),"key"u8.ToArray(),Guid.NewGuid()));
        Assert.Equal("DIRECT_ACTION_TRANSPORT_FAILED",error.Message);
        await using var slow=new ManifestHttpsFixture(async ctx=>{
            await ctx.Response.StartAsync();await Task.Delay(TimeSpan.FromSeconds(15),ctx.RequestAborted);
        });
        await slow.StartAsync();var watch=System.Diagnostics.Stopwatch.StartNew();
        var timeout=await Assert.ThrowsAsync<HttpRequestException>(()=>Send(slow.Policy(),"{}"u8.ToArray(),"key"u8.ToArray(),Guid.NewGuid()));
        Assert.Equal("DIRECT_ACTION_TIMEOUT",timeout.Message);Assert.InRange(watch.Elapsed,TimeSpan.FromSeconds(9),TimeSpan.FromSeconds(14));
    }

}
