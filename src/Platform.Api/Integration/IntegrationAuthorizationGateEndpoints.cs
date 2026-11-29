using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Connections.Features;
using Platform.Api.Operations;

namespace Platform.Api.Integration;

// Only a runtime that verifies the actual peer, issuer, current trust and
// committed authorization may return a result. No runtime is registered yet.
internal interface IIntegrationGateRuntime
{
    Task<IntegrationAuthorizationDecisionResult?> CheckAsync(X509Certificate2 peer,AuthorizationGateInput input,Guid correlation,CancellationToken ct);
}

internal static class IntegrationAuthorizationGateEndpoints
{
    internal static void MapIntegrationAuthorizationGate(this WebApplication app) =>
        app.MapPost("/api/v1/integrations/authorization-checks",HandleAsync).AllowAnonymous();

    private static async Task HandleAsync(HttpContext context)
    {
        var correlation=Guid.NewGuid(); context.Response.Headers.CacheControl="no-store";
        if (!context.Request.IsHttps || context.Features.Get<ITlsHandshakeFeature>() is null || context.Connection.ClientCertificate is not { } peer)
        { await Error(context,401); return; }
        if (!ValidContentType(context.Request) || context.Request.ContentLength is >32768)
        { await Error(context,400); return; }
        var runtime=context.RequestServices.GetService<IIntegrationGateRuntime>();
        if (runtime is null) { await Error(context,503); return; }
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted); deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var started=Stopwatch.GetTimestamp(); var bytes=new byte[32769];
        try
        {
            var count=0; int read;
            while (count<bytes.Length && (read=await context.Request.Body.ReadAsync(bytes.AsMemory(count),deadline.Token))!=0) count+=read;
            if (count>32768 || !AuthorizationGateInput.TryParse(bytes.AsMemory(0,count),out var input) || input is null)
            { await Error(context,400); return; }
            var decision=await runtime.CheckAsync(peer,input,correlation,deadline.Token);
            var now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (Stopwatch.GetElapsedTime(started)>=TimeSpan.FromSeconds(5)) { await Error(context,503); return; }
            if (decision is null)
            {
                await context.Response.WriteAsJsonAsync(new { checkId=input.CheckId,decision="deny",expiresAt=now+1,reason="INTEGRATION_AUTH_DENIED",correlationId=correlation },deadline.Token);
                return;
            }
            if (decision.CheckId!=input.CheckId || decision.ExpiresAt<=now || decision.ExpiresAt>now+5) { await Error(context,503); return; }
            await context.Response.WriteAsJsonAsync(new { checkId=input.CheckId,decision="allow",expiresAt=decision.ExpiresAt },deadline.Token);
        }
        catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
        { if (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested) await Error(context,503); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static bool ValidContentType(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Content-Type",out var raw) || raw.Count!=1 || !MediaTypeHeaderValue.TryParse(raw[0],out var parsed)) return false;
        return string.Equals(parsed.MediaType,"application/json",StringComparison.OrdinalIgnoreCase) &&
            parsed.Parameters.All(p => string.Equals(p.Name,"charset",StringComparison.OrdinalIgnoreCase)) && parsed.Parameters.Count<=1 &&
            (parsed.CharSet is null || string.Equals(parsed.CharSet.Trim('"'),"utf-8",StringComparison.OrdinalIgnoreCase));
    }
    private static Task Error(HttpContext context,int status) => OperationalErrors.WriteProblemAsync(context,status,"INTEGRATION_AUTH_DENIED",context.RequestAborted);
}
