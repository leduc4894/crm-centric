using Npgsql;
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
}
