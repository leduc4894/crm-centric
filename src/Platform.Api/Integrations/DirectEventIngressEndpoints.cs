using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Platform.Api.Operations;
using Platform.Infrastructure.Integrations;

namespace Platform.Api.Integrations;

// Runtime is an explicit, prevalidated capability. Missing configuration must
// never install an unbounded limiter or an unauthenticated fallback.
internal sealed class DirectEventIngressRuntime
{
    private readonly SemaphoreSlim concurrent;
    private readonly int maximumConcurrent;
    private readonly Func<DirectRequest,CancellationToken,Task<DirectEventAdmissionResult>> process;
    internal DirectEventIngressRuntime(DirectEventRateLimiter limiter,int maxConcurrent,TimeSpan bodyTimeout,
        Func<DirectRequest,CancellationToken,Task<DirectEventAdmissionResult>> process)
    {
        if(limiter is null || process is null || maxConcurrent is <1 or >256 || bodyTimeout<TimeSpan.FromMilliseconds(100) || bodyTimeout>TimeSpan.FromMinutes(2))
            throw new ArgumentException("DIRECT_INGRESS_CONFIGURATION_INVALID");
        Limiter=limiter;maximumConcurrent=maxConcurrent;concurrent=new(maxConcurrent,maxConcurrent);BodyTimeout=bodyTimeout;this.process=process;
    }
    internal DirectEventRateLimiter Limiter {get;}
    internal TimeSpan BodyTimeout {get;}
    internal int ActiveCount => maximumConcurrent-concurrent.CurrentCount;
    internal Task<DirectEventAdmissionResult> ProcessAsync(DirectRequest request,CancellationToken ct)=>process(request,ct);
    internal IDisposable? TryEnter()
    {
        if(!concurrent.Wait(0))return null;
        return new Lease(concurrent);
    }
    private sealed class Lease(SemaphoreSlim semaphore):IDisposable
    {
        private SemaphoreSlim? owner=semaphore;
        public void Dispose()=>Interlocked.Exchange(ref owner,null)?.Release();
    }
    internal static DirectEventIngressRuntime? FromConfiguration(IConfiguration configuration,
        Func<DirectRequest,CancellationToken,Task<DirectEventAdmissionResult>> process)
    {
        var limiter=DirectEventRateLimiter.FromConfiguration(configuration);
        if(limiter is null || !int.TryParse(configuration["DirectEvents:MaxConcurrentRequests"],NumberStyles.None,CultureInfo.InvariantCulture,out var maximum) || maximum is <1 or >256 ||
            !int.TryParse(configuration["DirectEvents:BodyTimeoutMilliseconds"],NumberStyles.None,CultureInfo.InvariantCulture,out var milliseconds) || milliseconds is <100 or >120000)
            return null;
        return new(limiter,maximum,TimeSpan.FromMilliseconds(milliseconds),process);
    }
    internal static DirectEventIngressRuntime? CreateConfigured(IConfiguration configuration,IDirectEventBindingResolver resolver,DirectEventInboxStore store)
    {
        var bounds=FromConfiguration(configuration,(_,_)=>Task.FromResult(new DirectEventAdmissionResult(503,"INGEST_UNAVAILABLE",Guid.NewGuid())));
        return bounds is null ? null : Create(bounds.Limiter,bounds.maximumConcurrent,bounds.BodyTimeout,resolver,store);
    }
    internal static DirectEventIngressRuntime Create(DirectEventRateLimiter limiter,int maximum,TimeSpan bodyTimeout,
        IDirectEventBindingResolver resolver,DirectEventInboxStore store)
    {
        var verifier=new DirectEventVerifier(resolver,limiter);
        return new(limiter,maximum,bodyTimeout,async (request,ct)=>
        {
            var verified=await verifier.VerifyAfterRateLimitAsync(request,ct);
            return verified.Success ? await store.AdmitAsync(verified,ct) : new(verified.StatusCode,verified.Reason,verified.CorrelationId);
        });
    }
}

internal static class DirectEventIngressEndpoints
{
    private const string Path="/api/v1/integrations/direct-events";
    private const int Maximum=256*1024;
    // Map every method so rejected methods also receive reason token and correlation.
    internal static void MapDirectEventIngressEndpoints(this IEndpointRouteBuilder endpoints) => endpoints.Map(Path,Handle);
    private static async Task Handle(HttpContext context,IConfiguration configuration)
    {
        var ct=context.RequestAborted;
        Task Error(int status,string reason)=>OperationalErrors.WriteProblemAsync(context,status,reason,ct);
        if(!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.Headers.Allow="POST";
            // HEAD has no response body, so preserve the reason in a header.
            context.Response.Headers["X-Reason-Token"]="WEBHOOK_METHOD_UNSUPPORTED";
            await Error(405,"WEBHOOK_METHOD_UNSUPPORTED");return;
        }
        // Host-wide forwarded headers can rewrite scheme/peer/target before us.
        // No trusted-original-target proxy contract has been configured here.
        if(string.Equals(configuration["FORWARDEDHEADERS_ENABLED"],"true",StringComparison.OrdinalIgnoreCase))
        { await Error(503,"TLS_CONFIGURATION_INVALID");return; }
        var rawTarget=context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (!context.Request.IsHttps) { await Error(400,"HTTPS_REQUIRED");return; }
        if (!string.Equals(rawTarget,Path,StringComparison.Ordinal)) { await Error(400,"WEBHOOK_HEADER_INVALID");return; }
        var runtime=context.RequestServices.GetService<DirectEventIngressRuntime>() ?? context.RequestServices.GetService<DirectEventIngressHost>()?.Runtime;
        if (!string.Equals(configuration["DirectEvents:Enabled"],"true",StringComparison.OrdinalIgnoreCase) || runtime?.Limiter is null)
        { await Error(503,"INGEST_UNAVAILABLE");return; }
        if (!runtime.Limiter.TryAcquire()) { await Error(429,"RATE_LIMITED");return; }
        using var lease=runtime.TryEnter();
        if(lease is null){await Error(429,"RATE_LIMITED");return;}
        if (context.Request.ContentLength is > Maximum) { await Error(413,"PAYLOAD_TOO_LARGE");return; }
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(runtime.BodyTimeout);
        var bytes=new byte[Maximum+1];var offset=0;
        try
        {
            while(offset<bytes.Length)
            {
                var read=await context.Request.Body.ReadAsync(bytes.AsMemory(offset),deadline.Token);
                if(read==0)break;
                offset+=read;
            }
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested)
        { await Error(503,"INGEST_UNAVAILABLE");return; }
        if(offset>Maximum){await Error(413,"PAYLOAD_TOO_LARGE");return;}
        var headers=context.Request.Headers.ToDictionary(h=>h.Key,h=>h.Value.Select(x=>x ?? "").ToArray(),StringComparer.OrdinalIgnoreCase);
        var encoding=context.Request.Headers.ContentEncoding;
        if(encoding.Count>1){await Error(415,"CONTENT_TYPE_UNSUPPORTED");return;}
        var request=new DirectRequest(context.Request.Method,rawTarget!,context.Request.ContentType ?? "",encoding.Count==0?null:encoding[0],headers,bytes[..offset],DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var result=await runtime.ProcessAsync(request,ct);
        if(result.StatusCode==202 && result.InboxId is { } inbox && result.Status is "accepted" or "duplicate")
        {
            context.Response.StatusCode=202;
            await context.Response.WriteAsJsonAsync(new { inboxId=inbox,status=result.Status },ct);
            return;
        }
        await Error(result.StatusCode is >=400 and <=599?result.StatusCode:503,result.StatusCode is >=400 and <=599?result.Reason:"INGEST_UNAVAILABLE");
    }
}
