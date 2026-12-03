using System.Net;
using Integration.Fixtures;
using Microsoft.AspNetCore.Http;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectActionSecurityTests
{
    private static Task<DirectActionHttpResponse> Send(EndpointPolicy policy, byte[] body, byte[] key, Guid action, CancellationToken ct = default)
        => policy.SendDirectActionAsync(new Uri("https://demo.example.net"), "POST", "/manifest", body, key, action, ct);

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
}
