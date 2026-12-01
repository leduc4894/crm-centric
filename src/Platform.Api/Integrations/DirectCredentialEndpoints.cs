using Platform.Api.Identity;
using Platform.Api.Operations;
using Platform.Infrastructure.Integrations;

namespace Platform.Api.Integrations;

// Credentials stay unavailable until an independently reviewed restore fence exists.
// These routes never inspect request bodies or contact a secret provider.
internal static class DirectCredentialEndpoints
{
    internal static void MapDirectCredentialEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var routes = endpoints.MapGroup("/api/v1/integrations/connections/{id}")
            .RequireAuthorization().WithMetadata(new RequireAccessToken());
        routes.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            if (TenantAuthorization.HasScope(context.User, "integrations.install")) return await next(invocation);
            await OperationalErrors.WriteProblemAsync(context, 403, "INSUFFICIENT_SCOPE", context.RequestAborted);
            return Results.Empty;
        });
        routes.MapGet("/credentials", UnavailableAsync);
        routes.MapPut("/credentials/{slot}", UnavailableAsync);
        routes.MapDelete("/credentials/{slot}", UnavailableAsync);
        routes.MapPost("/credentials/{slot}/test", UnavailableAsync);
        routes.MapGet("/credential-operations/{operationId}", UnavailableAsync);
    }

    private static Task UnavailableAsync(HttpContext context, IConfiguration configuration, string id) =>
        TenantEndpointTransaction.RunAsync(context, configuration, false, async (db, tx, tenant, commit) =>
        {
            if (!Guid.TryParseExact(id, "D", out var connectionId) ||
                (context.Request.RouteValues.TryGetValue("slot", out var slot) &&
                 slot?.ToString() is not ("outbound-api-key" or "inbound-hmac")) ||
                (context.Request.RouteValues.TryGetValue("operationId", out var operationId) &&
                 !Guid.TryParseExact(operationId?.ToString(), "D", out _)))
            {
                await OperationalErrors.WriteProblemAsync(context, 400, "REQUEST_INVALID", context.RequestAborted);
                return;
            }
            var connection = await DirectConnectionStore.ReadAsync(db, tx, tenant, connectionId,
                context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value, context.RequestAborted);
            if (connection is null)
            {
                await OperationalErrors.WriteProblemAsync(context, 404, "NOT_FOUND", context.RequestAborted);
                return;
            }
            await commit();
            await OperationalErrors.WriteProblemAsync(context, 503, "DIRECT_RESTORE_FENCE_REQUIRED", context.RequestAborted);
        }, TenantPermission.IntegrationsInstall, "DIRECT_CONNECTION_UNAVAILABLE");
}
