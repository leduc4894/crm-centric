using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Integration.Fixtures;

// A fixed loopback witness. Only the reply to the selected successful CAS is discarded.
internal sealed class VaultReplayResponseLoss : IAsyncDisposable
{
    private readonly WebApplication server;
    private readonly HttpClient upstream;
    private readonly string token;
    private string? dropPath;
    internal bool Dropped { get; private set; }
    internal Uri Endpoint => new(server.Urls.Single());

    internal VaultReplayResponseLoss(VaultFixture witness,string token)
    {
        this.token=token;
        upstream=new HttpClient(new SocketsHttpHandler { AllowAutoRedirect=false,UseCookies=false,UseProxy=false }) { BaseAddress=witness.Endpoint };
        upstream.DefaultRequestHeaders.Add("X-Vault-Token",token);
        var builder=WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(host=>host.Listen(IPAddress.Loopback,0));
        server=builder.Build();
        server.Run(Forward);
    }

    internal Task StartAsync()=>server.StartAsync();
    internal void DropFor(Guid receiver,Guid check)=>dropPath=$"/v1/fixture/data/authorization-replay/{receiver:N}/{check:N}";

    private async Task Forward(HttpContext context)
    {
        var path=context.Request.Path.Value;
        if (context.Request.Headers["X-Vault-Token"]!=token || path is null ||
            !(path is "/v1/sys/health" or "/v1/sys/capabilities-self" or "/v1/sys/internal/ui/mounts/fixture" ||
              path.StartsWith("/v1/fixture/data/authorization-replay/",StringComparison.Ordinal)))
        {
            context.Response.StatusCode=403;
            return;
        }
        using var request=new HttpRequestMessage(new HttpMethod(context.Request.Method),path);
        if (context.Request.Method=="POST")
        {
            request.Content=new StreamContent(context.Request.Body);
            request.Content.Headers.ContentType=new("application/json");
        }
        using var reply=await upstream.SendAsync(request,context.RequestAborted);
        if (reply.StatusCode==HttpStatusCode.OK && path==dropPath && context.Request.Method=="POST")
        {
            Dropped=true;
            context.Abort();
            return;
        }
        context.Response.StatusCode=(int)reply.StatusCode;
        await reply.Content.CopyToAsync(context.Response.Body,context.RequestAborted);
    }

    public async ValueTask DisposeAsync()
    {
        await server.DisposeAsync();
        upstream.Dispose();
    }
}
