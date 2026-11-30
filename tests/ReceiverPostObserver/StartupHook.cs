using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

[assembly: HostingStartup(typeof(ReceiverPostObserver))]

// The disposable child process loads this test assembly before building the web host.
// No application or CRM assembly is referenced.
internal static class StartupHook
{
    public static void Initialize() { }
}

public sealed class ReceiverPostObserver : IHostingStartup, IStartupFilter
{
    public void Configure(IWebHostBuilder builder) =>
        builder.ConfigureServices(services=>services.AddSingleton<IStartupFilter,ReceiverPostObserver>());

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app=>
    {
        var path=Environment.GetEnvironmentVariable("TEST_RECEIVER_POST_OBSERVATIONS") ??
            throw new InvalidOperationException("Missing observation file");
        var healthPath=Environment.GetEnvironmentVariable("TEST_RECEIVER_HEALTH_PATH") ?? throw new InvalidOperationException("Missing fixture health path");
        app.Use(async (context,proceed)=>
        {
            if (HttpMethods.IsGet(context.Request.Method))
            {
                var rawTarget=context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()?.RawTarget;
                if (rawTarget==healthPath || rawTarget=="/health")
                {
                    await File.AppendAllTextAsync(path,"GET "+rawTarget+Environment.NewLine,context.RequestAborted);
                    // Route the exact signed fixture alias to the independent module's own health handler.
                    if (rawTarget==healthPath)
                    {
                        if (File.Exists(path+".unhealthy"))
                        {
                            await context.Response.WriteAsJsonAsync(new {status="unhealthy"},context.RequestAborted);
                            return;
                        }
                        context.Request.Path="/health";
                    }
                }
            }
            if (HttpMethods.IsPost(context.Request.Method) && context.Request.Path=="/.well-known/crm-installation-challenge")
            {
                context.Request.EnableBuffering(4096,4096);
                using var json=await JsonDocument.ParseAsync(context.Request.Body,cancellationToken:context.RequestAborted);
                var id=json.RootElement.GetProperty("challengeId").GetGuid();
                context.Request.Body.Position=0;
                // Only the public challenge identifier crosses the process boundary.
                await File.AppendAllTextAsync(path,id.ToString("D")+Environment.NewLine,context.RequestAborted);
            }
            await proceed(context);
        });
        next(app);
    };
}
