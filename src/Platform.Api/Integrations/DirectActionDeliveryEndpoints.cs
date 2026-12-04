using Npgsql;
using System.Text.Json;
using Platform.Api.Crm;
using Platform.Api.Identity;
using Platform.Api.Operations;

namespace Platform.Api.Integrations;

internal static class DirectActionDeliveryEndpoints
{
    internal static void MapDirectActionDeliveryEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/integrations/actions/{actionId}", ReadAsync)
            .RequireAuthorization().WithMetadata(new RequireAccessToken());
        endpoints.MapPost("/api/v1/integrations/actions/{actionId}/reconciliation", ReconcileAsync)
            .RequireAuthorization().WithMetadata(new RequireAccessToken());
    }

    private static async Task ReadAsync(HttpContext ctx, IConfiguration config, string actionId)
    {
        ctx.Response.Headers.CacheControl="no-store";
        if (!TenantAuthorization.HasScope(ctx.User,"integrations.install"))
        {await OperationalErrors.WriteProblemAsync(ctx,403,"INSUFFICIENT_SCOPE",ctx.RequestAborted);return;}
        if (!Guid.TryParseExact(actionId,"D",out var id))
        {await OperationalErrors.WriteProblemAsync(ctx,400,"REQUEST_INVALID",ctx.RequestAborted);return;}
        await TenantEndpointTransaction.RunAsync(ctx,config,false,async (db,tx,tenant,commit) =>
        {
            await using var command=new NpgsqlCommand("SELECT id,state,attempt_count,reason_token,correlation,version FROM platform.read_direct_action_status($1,$2,$3,$4)",db,tx);
            command.Parameters.AddWithValue(tenant);command.Parameters.AddWithValue(id);
            command.Parameters.AddWithValue(ctx.User.FindFirst("iss")!.Value);command.Parameters.AddWithValue(ctx.User.FindFirst("sub")!.Value);
            await using var reader=await command.ExecuteReaderAsync(ctx.RequestAborted);
            if (!await reader.ReadAsync(ctx.RequestAborted))
            {await reader.DisposeAsync();await OperationalErrors.WriteProblemAsync(ctx,404,"NOT_FOUND",ctx.RequestAborted);return;}
            var body=new {actionId=reader.GetGuid(0),state=reader.GetString(1),attemptCount=reader.GetInt64(2),reasonToken=reader.GetString(3),correlationId=reader.GetGuid(4).ToString("D")};
            var version=reader.GetInt64(5);await reader.DisposeAsync();await commit();
            ctx.Response.Headers.ETag=MembershipPreconditions.Format(version);
            await ctx.Response.WriteAsJsonAsync(body,ctx.RequestAborted);
        },TenantPermission.IntegrationsInstall,"DIRECT_ACTION_UNAVAILABLE");
    }
    private static async Task ReconcileAsync(HttpContext ctx, IConfiguration config, string actionId)
    {
        var ct=ctx.RequestAborted;
        ctx.Response.Headers.CacheControl="no-store";
        if (!TenantAuthorization.HasScope(ctx.User,"integrations.install"))
        {await OperationalErrors.WriteProblemAsync(ctx,403,"INSUFFICIENT_SCOPE",ct);return;}
        await TenantEndpointTransaction.RunAsync(ctx,config,false,async (db,tx,tenant,commit) =>
        {
            var condition=MembershipPreconditions.Parse(ctx.Request.Headers.IfMatch,out var expected);
            if(condition!=MembershipPreconditionResult.Valid)
            {var missing=condition==MembershipPreconditionResult.Missing;await OperationalErrors.WriteProblemAsync(ctx,missing?428:400,missing?"PRECONDITION_REQUIRED":"PRECONDITION_INVALID",ct);return;}
            var keys=ctx.Request.Headers["Idempotency-Key"];
            if (!Guid.TryParseExact(actionId,"D",out var action) || keys.Count!=1 || !Guid.TryParseExact(keys[0],"D",out var key) || key==Guid.Empty || !ctx.Request.HasJsonContentType())
            {await OperationalErrors.WriteProblemAsync(ctx,400,"REQUEST_INVALID",ct);return;}
            string outcome,reason;
            try
            {
                var buffer=new byte[4097];var length=await ctx.Request.Body.ReadAtLeastAsync(buffer,buffer.Length,false,ct);
                if(length==buffer.Length) throw new JsonException();
                using var doc=JsonDocument.Parse(buffer.AsMemory(0,length),new JsonDocumentOptions{MaxDepth=8,AllowDuplicateProperties=false});
                var root=doc.RootElement;
                if(root.ValueKind!=JsonValueKind.Object || root.EnumerateObject().Count()!=2 ||
                    !root.TryGetProperty("outcome",out var o) || o.ValueKind!=JsonValueKind.String ||
                    !root.TryGetProperty("reason",out var r) || r.ValueKind!=JsonValueKind.String) throw new JsonException();
                outcome=o.GetString()!;reason=r.GetString()!;
                if(outcome is not ("confirmed_success" or "confirmed_not_applied") || string.IsNullOrWhiteSpace(reason) || reason.Length>512) throw new JsonException();
            }
            catch(JsonException) {await OperationalErrors.WriteProblemAsync(ctx,400,"REQUEST_INVALID",ct);return;}
            await using var cmd=new NpgsqlCommand("SELECT status,result_state,result_version,attempt_count,result_correlation FROM platform.reconcile_direct_action($1,$2,$3,$4,$5,$6,$7,$8,$9)",db,tx);
            foreach(var value in new object[]{tenant,action,expected,key,outcome,reason,ctx.User.FindFirst("iss")!.Value,ctx.User.FindFirst("sub")!.Value,Guid.NewGuid()})cmd.Parameters.AddWithValue(value);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct)) {await reader.DisposeAsync();await OperationalErrors.WriteProblemAsync(ctx,503,"DIRECT_ACTION_UNAVAILABLE",ct);return;}
            var status=reader.GetString(0);
            if(status!="ok")
            {
                await reader.DisposeAsync();
                var (code,token)=status switch {"not_found"=>(404,"NOT_FOUND"),"stale"=>(412,"VERSION_CONFLICT"),"expired"=>(409,"ACTION_PAYLOAD_EXPIRED"),"fencing_required"=>(409,"ACTION_RECONCILIATION_FENCING_REQUIRED"),"budget_exhausted"=>(409,"ACTION_RETRY_BUDGET_EXHAUSTED"),"inactive"=>(409,"CONNECTION_INACTIVE"),_=>(409,"ACTION_RECONCILIATION_CONFLICT")};
                await OperationalErrors.WriteProblemAsync(ctx,code,token,ct);return;
            }
            var state=reader.GetString(1);var version=reader.GetInt64(2);var count=reader.GetInt64(3);var correlation=reader.GetGuid(4);
            await reader.DisposeAsync();await commit();
            ctx.Response.Headers.ETag=MembershipPreconditions.Format(version);
            await ctx.Response.WriteAsJsonAsync(new {actionId=action,state,attemptCount=count,reasonToken="OK",correlationId=correlation.ToString("D")},ct);
        },TenantPermission.IntegrationsInstall,"DIRECT_ACTION_UNAVAILABLE");
    }
}
