using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Platform.Api.Integrations;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectEventHttpBoundaryTests : IAsyncLifetime
{
    private readonly PostgresFixture db=new();
    public Task InitializeAsync()=>db.InitializeAsync();
    public Task DisposeAsync()=>db.DisposeAsync();
    [Fact]
    public async Task Missing_runtime_and_missing_limiter_fail_closed()
    {
        using var factory=Factory(null);using var client=factory.CreateClient(new(){BaseAddress=new Uri("https://localhost")});
        using var response=await client.PostAsync("/api/v1/integrations/direct-events",new StringContent("{}"));
        await Problem(response,HttpStatusCode.ServiceUnavailable,"INGEST_UNAVAILABLE");
    }
    [Fact]
    public async Task Singleton_limiter_runs_before_body_reads_and_oversize_chunked_is_bounded()
    {
        var count=0;var runtime=new DirectEventIngressRuntime(new DirectEventRateLimiter(1,TimeSpan.FromMinutes(1)),2,TimeSpan.FromSeconds(2),(request,ct)=>{count++;return Task.FromResult(new DirectEventAdmissionResult(202,"OK",Guid.NewGuid(),Guid.NewGuid(),"accepted"));});
        using var factory=Factory(runtime);using var client=factory.CreateClient(new(){BaseAddress=new Uri("https://localhost")});
        using var first=await client.PostAsync("/api/v1/integrations/direct-events",Json("{}"));Assert.True(first.StatusCode==HttpStatusCode.Accepted,$"Synthetic response: {await first.Content.ReadAsStringAsync()}");Assert.Equal(1,count);
        var watched=new ProbeContent(new byte[262145]);using var second=await client.PostAsync("/api/v1/integrations/direct-events",watched);
        await Problem(second,HttpStatusCode.TooManyRequests,"RATE_LIMITED");Assert.Equal(1,count);
        var runtime2=new DirectEventIngressRuntime(new DirectEventRateLimiter(2,TimeSpan.FromMinutes(1)),2,TimeSpan.FromSeconds(2),(request,ct)=>{count++;return Task.FromResult(new DirectEventAdmissionResult(202,"OK",Guid.NewGuid(),Guid.NewGuid(),"accepted"));});
        using var factory2=Factory(runtime2);using var client2=factory2.CreateClient(new(){BaseAddress=new Uri("https://localhost")});
        using var large=await client2.PostAsync("/api/v1/integrations/direct-events",new ProbeContent(new byte[262145]));await Problem(large,HttpStatusCode.RequestEntityTooLarge,"PAYLOAD_TOO_LARGE");Assert.Equal(1,count);
    }
    [Fact]
    public async Task Exact_raw_target_and_tls_are_enforced_before_processing()
    {
        var calls=0;var runtime=new DirectEventIngressRuntime(new DirectEventRateLimiter(10,TimeSpan.FromMinutes(1)),2,TimeSpan.FromSeconds(2),(request,ct)=>{calls++;return Task.FromResult(new DirectEventAdmissionResult(202,"OK",Guid.NewGuid(),Guid.NewGuid(),"accepted"));});
        using var factory=Factory(runtime);using var client=factory.CreateClient(new(){BaseAddress=new Uri("https://localhost")});
        using var query=await client.PostAsync("/api/v1/integrations/direct-events?x=1",Json("{}"));await Problem(query,HttpStatusCode.BadRequest,"WEBHOOK_HEADER_INVALID");
        using var insecure=await client.PostAsync("http://localhost/api/v1/integrations/direct-events",Json("{}"));await Problem(insecure,HttpStatusCode.BadRequest,"HTTPS_REQUIRED");Assert.Equal(0,calls);
    }
    [Fact]
    public void Missing_or_invalid_budget_configuration_fails_closed()
    {
        var configuration=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
            ["DirectEvents:RateLimit:Requests"]="5",["DirectEvents:RateLimit:WindowSeconds"]="60" }).Build();
        Task<DirectEventAdmissionResult> Handler(DirectRequest request,CancellationToken ct)=>Task.FromResult(new DirectEventAdmissionResult(503,"INGEST_UNAVAILABLE",Guid.NewGuid()));
        Assert.Null(DirectEventIngressRuntime.FromConfiguration(configuration,Handler));
        configuration["DirectEvents:MaxConcurrentRequests"]="0";configuration["DirectEvents:BodyTimeoutMilliseconds"]="1000";
        Assert.Null(DirectEventIngressRuntime.FromConfiguration(configuration,Handler));
        configuration["DirectEvents:MaxConcurrentRequests"]="2";configuration["DirectEvents:BodyTimeoutMilliseconds"]="0";
        Assert.Null(DirectEventIngressRuntime.FromConfiguration(configuration,Handler));
        configuration["DirectEvents:BodyTimeoutMilliseconds"]="1000";
        Assert.NotNull(DirectEventIngressRuntime.FromConfiguration(configuration,Handler));
    }
    [Fact]
    public async Task Automatic_forwarding_is_rejected_before_processing()
    {
        var calls=0;var runtime=new DirectEventIngressRuntime(new DirectEventRateLimiter(10,TimeSpan.FromMinutes(1)),2,TimeSpan.FromSeconds(2),(request,ct)=>{calls++;return Task.FromResult(new DirectEventAdmissionResult(202,"OK",Guid.NewGuid(),Guid.NewGuid(),"accepted"));});
        using var factory=Factory(runtime,true);using var client=factory.CreateClient(new(){BaseAddress=new Uri("http://localhost")});
        using var request=new HttpRequestMessage(HttpMethod.Post,"/api/v1/integrations/direct-events");request.Content=Json("{}");request.Headers.TryAddWithoutValidation("X-Forwarded-Proto","https");request.Headers.TryAddWithoutValidation("X-Original-URI","/rewritten");
        using var response=await client.SendAsync(request);await Problem(response,HttpStatusCode.ServiceUnavailable,"TLS_CONFIGURATION_INVALID");Assert.Equal(0,calls);
    }
    [Fact]
    public async Task Duplicate_security_headers_fail_before_binding_or_admission()
    {
        var binding=new RejectBinding();var limiter=new DirectEventRateLimiter(3,TimeSpan.FromMinutes(1));
        var runtime=DirectEventIngressRuntime.Create(limiter,2,TimeSpan.FromSeconds(2),binding,null!);
        using var factory=Factory(runtime);using var client=factory.CreateClient(new(){BaseAddress=new Uri("https://localhost")});
        using var request=new HttpRequestMessage(HttpMethod.Post,"/api/v1/integrations/direct-events");request.Content=Json("{}");
        request.Headers.TryAddWithoutValidation("X-Connection-Id",Guid.NewGuid().ToString("D"));request.Headers.TryAddWithoutValidation("X-Webhook-Key-Id","synthetic");
        request.Headers.TryAddWithoutValidation("X-Event-Timestamp",DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());request.Headers.TryAddWithoutValidation("X-Event-Id",new[]{"a","b"});
        request.Headers.TryAddWithoutValidation("X-Event-Schema-Version","1");request.Headers.TryAddWithoutValidation("X-Event-Signature","v1="+new string('0',64));
        using var response=await client.SendAsync(request);await Problem(response,HttpStatusCode.BadRequest,"WEBHOOK_HEADER_INVALID");Assert.Equal(0,binding.Calls);
    }
    private sealed class RejectBinding:IDirectEventBindingResolver
    {
        public int Calls {get;private set;}
        public Task<DirectBindingResult> ResolveAsync(Guid connection,string keyId,CancellationToken ct){Calls++;return Task.FromResult(new DirectBindingResult(DirectBindingStatus.NotFound));}
    }
    private ApiFactory Factory(DirectEventIngressRuntime? runtime,bool forwarded=false)=>new(new Dictionary<string,string?>{["ConnectionStrings:Platform"]=db.ApplicationConnectionString,["DirectEvents:Enabled"]="true",["FORWARDEDHEADERS_ENABLED"]=forwarded?"true":"false"},services=>
    {
        services.AddSingleton<IStartupFilter,TestServerRawTarget>();
        if(runtime is not null)services.AddSingleton(runtime);
    });
    // TestServer omits Kestrel's raw-target feature. This test-only filter
    // supplies it for the ordinary synthetic paths exercised below.
    private sealed class TestServerRawTarget:IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)=>app=>
        {
            app.Use(async (context,proceed)=>
            {
                var feature=context.Features.Get<IHttpRequestFeature>();
                if(feature is not null && string.IsNullOrEmpty(feature.RawTarget))
                    feature.RawTarget=(context.Request.PathBase+context.Request.Path).Value+context.Request.QueryString.Value;
                await proceed();
            });
            next(app);
        };
    }
    private static HttpContent Json(string text){var content=new StringContent(text);content.Headers.ContentType=new MediaTypeHeaderValue("application/cloudevents+json");return content;}
    private static async Task Problem(HttpResponseMessage response,HttpStatusCode code,string reason)
    {var payload=await response.Content.ReadAsStringAsync();Assert.True(response.StatusCode==code,$"Synthetic response: {payload}");using var body=JsonDocument.Parse(payload);Assert.Equal(reason,body.RootElement.GetProperty("reasonToken").GetString());Assert.False(string.IsNullOrEmpty(body.RootElement.GetProperty("correlationId").GetString()));}
    private sealed class ProbeContent(byte[] bytes):HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream,TransportContext? context)=>stream.WriteAsync(bytes).AsTask();
        protected override bool TryComputeLength(out long length){length=0;return false;}
        protected override void SerializeToStream(Stream stream,TransportContext? context,CancellationToken cancellationToken)=>stream.Write(bytes);
    }
}
