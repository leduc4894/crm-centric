using Npgsql;
using Platform.Api.Identity;
using Platform.Api.Operations;
using Platform.Infrastructure.Integrations;

namespace Platform.Api.Integrations;

internal static class DirectConnectionLifecycleEndpoints
{
    internal static void MapDirectConnectionLifecycleEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var routes = endpoints.MapGroup("/api/v1/integrations/connections/{id}").RequireAuthorization().WithMetadata(new RequireAccessToken());
        routes.AddEndpointFilter(async (invocation, next) =>
        {
            if (TenantAuthorization.HasScope(invocation.HttpContext.User, "integrations.install")) return await next(invocation);
            await Error(invocation.HttpContext, 403, "INSUFFICIENT_SCOPE");
            return Results.Empty;
        });
        routes.MapPost("/activate", (HttpContext context, IConfiguration configuration, string id) => Transition(context, configuration, id, "active"));
        routes.MapPost("/disable", (HttpContext context, IConfiguration configuration, string id) => Transition(context, configuration, id, "disabled"));
    }

    private static Task Error(HttpContext context, int status, string reason) =>
        OperationalErrors.WriteProblemAsync(context, status, reason, context.RequestAborted);

    private static Task Transition(HttpContext context, IConfiguration configuration, string id, string state) =>
        TenantEndpointTransaction.RunAsync(context, configuration, true, async (db, tx, tenant, commit) =>
        {
            if (!Guid.TryParseExact(id, "D", out var connection)) { await Error(context, 400, "REQUEST_INVALID"); return; }
            var current = await DirectConnectionStore.ReadAsync(db, tx, tenant, connection,
                context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value, context.RequestAborted);
            if (current is null) { await Error(context, 404, "NOT_FOUND"); return; }
            if (state == "active" && !string.Equals(configuration["DirectConnections:LifecycleEnabled"], "true", StringComparison.OrdinalIgnoreCase))
            { await Error(context, 503, "DIRECT_LIFECYCLE_DISABLED"); return; }
            var precondition = MembershipPreconditions.Parse(context.Request.Headers.IfMatch, out var version);
            if (precondition != MembershipPreconditionResult.Valid)
            {
                await Error(context, precondition == MembershipPreconditionResult.Missing ? 428 : 400,
                    precondition == MembershipPreconditionResult.Missing ? "PRECONDITION_REQUIRED" : "PRECONDITION_INVALID");
                return;
            }
            if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
            { await Error(context, 400, "REQUEST_INVALID"); return; }
            await using var command = new NpgsqlCommand("SELECT * FROM platform.transition_direct_connection($1,$2,$3,$4,$5,$6,$7)", db, tx);
            foreach (object value in new object[] { tenant, connection, version, state, context.User.FindFirst("iss")!.Value,
                context.User.FindFirst("sub")!.Value, context.TraceIdentifier }) command.Parameters.Add(new NpgsqlParameter { Value = value });
            string status; DirectConnection? updated = null;
            await using (var reader = await command.ExecuteReaderAsync(context.RequestAborted))
            {
                if (!await reader.ReadAsync(context.RequestAborted)) { await Error(context, 503, "DIRECT_CONNECTION_UNAVAILABLE"); return; }
                status = reader.GetString(0);
                if (status == "updated") updated = new(connection, reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4));
            }
            if (status == "not_found") { await Error(context, 404, "NOT_FOUND"); return; }
            if (status == "stale") { await Error(context, 412, "VERSION_CONFLICT"); return; }
            if (status == "incomplete") { await Error(context, 409, "DIRECT_CONNECTION_INCOMPLETE"); return; }
            if (status == "conflict") { await Error(context, 409, "DIRECT_CONNECTION_STATE_CONFLICT"); return; }
            if (updated is null) { await Error(context, 503, "DIRECT_CONNECTION_UNAVAILABLE"); return; }
            await commit();
            context.Response.Headers.ETag = MembershipPreconditions.Format(updated.Version);
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(updated, context.RequestAborted);
        }, TenantPermission.IntegrationsInstall, "DIRECT_CONNECTION_UNAVAILABLE");
}
