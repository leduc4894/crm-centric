using System.Text;
using System.Text.Json;
using Platform.Api.Crm;
using Platform.Api.Identity;
using Platform.Api.Operations;
using Platform.Infrastructure.Integrations;

namespace Platform.Api.Integrations;

internal static class DirectConnectionEndpoints
{
    private const string Path = "/api/v1/integrations/connections";
    private const string StoreError = "DIRECT_CONNECTION_UNAVAILABLE";

    internal static void MapDirectConnectionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var routes = endpoints.MapGroup(Path).RequireAuthorization().WithMetadata(new RequireAccessToken());
        routes.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            if (TenantAuthorization.HasScope(context.User, "integrations.install")) return await next(invocation);
            await Error(context, 403, "INSUFFICIENT_SCOPE");
            return Results.Empty;
        });
        routes.MapPost("", CreateAsync);
        routes.MapGet("", ListAsync);
        routes.MapGet("/{id}", ReadAsync);
    }

    private static Task Error(HttpContext context, int status, string reason) =>
        OperationalErrors.WriteProblemAsync(context, status, reason, context.RequestAborted);

    private static (string Name, string Url)? Parse(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
                !root.TryGetProperty("name", out var n) || !root.TryGetProperty("baseUrl", out var u) ||
                n.ValueKind != JsonValueKind.String || u.ValueKind != JsonValueKind.String) return null;
            var name = n.GetString()!;
            var url = u.GetString()!;
            if (string.IsNullOrWhiteSpace(name) || !ContactEndpoints.ValidText(name) || name.EnumerateRunes().Count() > 128 ||
                url.EnumerateRunes().Count() > 2048 || !url.StartsWith("https://", StringComparison.Ordinal) ||
                url.Contains('?') || url.Contains('#') || url.Any(char.IsWhiteSpace) ||
                !Uri.IsWellFormedUriString(url, UriKind.Absolute) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri.Host.Length == 0 || url[8..].Split('/', 2)[0].Contains('@')) return null;
            return (name, url);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    private static async Task CreateAsync(HttpContext context, IConfiguration configuration)
    {
        var body = await ContactEndpoints.ReadAuthorizedBodyAsync(context, configuration, TenantPermission.IntegrationsInstall, 32768);
        if (body is null) return;
        if (Parse(body) is not {} request) { await Error(context, 400, "REQUEST_INVALID"); return; }
        await TenantEndpointTransaction.RunAsync(context, configuration, true, async (db, tx, tenant, commit) =>
        {
            var id = await DirectConnectionStore.CreateAsync(db, tx, tenant, request.Name, request.Url,
                context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value, context.TraceIdentifier, context.RequestAborted);
            await commit();
            context.Response.StatusCode = 201;
            context.Response.Headers.Location = $"{Path}/{id:D}";
            context.Response.Headers.ETag = MembershipPreconditions.Format(1);
            await context.Response.WriteAsJsonAsync(new DirectConnection(id, request.Name, request.Url, "draft", 1), context.RequestAborted);
        }, TenantPermission.IntegrationsInstall, StoreError);
    }

    private static Task ReadAsync(HttpContext context, IConfiguration configuration, string id) =>
        TenantEndpointTransaction.RunAsync(context, configuration, false, async (db, tx, tenant, commit) =>
        {
            if (!Guid.TryParseExact(id, "D", out var key)) { await Error(context, 400, "REQUEST_INVALID"); return; }
            var row = await DirectConnectionStore.ReadAsync(db, tx, tenant, key,
                context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value, context.RequestAborted);
            if (row is null) { await Error(context, 404, "NOT_FOUND"); return; }
            await commit();
            context.Response.Headers.ETag = MembershipPreconditions.Format(row.Version);
            await context.Response.WriteAsJsonAsync(row, context.RequestAborted);
        }, TenantPermission.ActiveMembership, StoreError);

    private static Task ListAsync(HttpContext context, IConfiguration configuration) =>
        TenantEndpointTransaction.RunAsync(context, configuration, false, async (db, tx, tenant, commit) =>
        {
            var query = context.Request.Query;
            if (query.Any(p => p.Key is not ("limit" or "cursor") || p.Value.Count != 1) ||
                (query.ContainsKey("limit") && (!int.TryParse(query["limit"], out var parsedLimit) || parsedLimit < 1 || parsedLimit > 100)) ||
                (query.ContainsKey("cursor") && !Guid.TryParseExact(query["cursor"], "D", out _)))
            { await Error(context, 400, "REQUEST_INVALID"); return; }
            var limit = query.ContainsKey("limit") ? int.Parse(query["limit"]!) : 25;
            Guid? cursor = query.ContainsKey("cursor") ? Guid.ParseExact(query["cursor"]!, "D") : null;
            var rows = await DirectConnectionStore.ListAsync(db, tx, tenant, cursor, limit + 1,
                context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value, context.RequestAborted);
            var more = rows.Count > limit;
            if (more) rows.RemoveAt(limit);
            await commit();
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(new { items = rows, nextCursor = more ? rows[^1].Id.ToString("D") : null }, context.RequestAborted);
        }, TenantPermission.ActiveMembership, StoreError);
}
