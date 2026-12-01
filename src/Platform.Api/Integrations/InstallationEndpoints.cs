using System.Text.Json;
using Npgsql;
using Platform.Api.Crm;
using Platform.Api.Identity;
using Platform.Api.Operations;

namespace Platform.Api.Integrations;

internal static partial class InstallationEndpoints
{
    private const string Path = "/api/v1/integrations/installations";

    internal static void MapInstallationEndpoints(this IEndpointRouteBuilder endpoints, string? mode)
    {
        if (mode is not ("enabled" or "read-only")) return;
        var routes = endpoints.MapGroup(Path).RequireAuthorization().WithMetadata(new RequireAccessToken());
        routes.MapGet("", ListAsync);
        routes.MapGet("/{id:guid}", DetailAsync);
        if (mode == "read-only")
        {
            routes.MapPost("", PausedAsync);
            routes.MapMethods("/{id:guid}", ["DELETE", "PATCH"], PausedAsync);
            routes.MapPost("/{id:guid}/approvals", PausedAsync);
            return;
        }
        routes.MapPost("", AdmitAsync);
        routes.MapMethods("/{id:guid}", ["DELETE", "PATCH"], ConditionalAsync);
        routes.MapPost("/{id:guid}/approvals", ConditionalAsync);
    }

    private static Task PausedAsync(HttpContext ctx, IConfiguration configuration) =>
        TenantEndpointTransaction.RunAsync(ctx, configuration, false,
            (_, _, _, _) => Error(ctx, 503, "INSTALL_REQUEST_UNAVAILABLE"),
            TenantPermission.IntegrationsInstall, "INSTALL_REQUEST_UNAVAILABLE");

    private static async Task AdmitAsync(HttpContext ctx, IConfiguration configuration)
    {
        var ct = ctx.RequestAborted;
        var body = await ContactEndpoints.ReadAuthorizedBodyAsync(ctx, configuration, TenantPermission.IntegrationsInstall);
        if (body is null) return;
        var keys = ctx.Request.Headers["Idempotency-Key"];
        if (keys.Count != 1 || !Guid.TryParseExact(keys[0], "D", out var key) || keys[0] != key.ToString("D"))
        {
            await OperationalErrors.WriteProblemAsync(ctx, 400, "INSTALL_REQUEST_KEY_INVALID", ct);
            return;
        }
        string? url = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 1 &&
                root.TryGetProperty("manifestUrl", out var value) && value.ValueKind == JsonValueKind.String)
                url = value.GetString();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { url = null; }
        if (url is null || url.Length > 2048 || !url.StartsWith("https://", StringComparison.Ordinal) ||
            !Uri.IsWellFormedUriString(url, UriKind.Absolute) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.UserInfo.Length != 0)
        {
            await OperationalErrors.WriteProblemAsync(ctx, 400, "REQUEST_INVALID", ct);
            return;
        }
        await TenantEndpointTransaction.RunAsync(ctx, configuration, true, async (connection, tx, tenant, commit) =>
        {
            await using var command = new NpgsqlCommand("SELECT platform.admit_installation($1,$2,$3,$4,$5)", connection, tx);
            foreach (object arg in new object[] { tenant, key, url, ctx.User.FindFirst("iss")!.Value, ctx.User.FindFirst("sub")!.Value })
                command.Parameters.Add(new NpgsqlParameter { Value = arg });
            if (await command.ExecuteScalarAsync(ct) is not Guid id)
            {
                await OperationalErrors.WriteProblemAsync(ctx, 409, "INSTALL_REQUEST_CONFLICT", ct);
                return;
            }
            await commit();
            ctx.Response.StatusCode = 202;
            ctx.Response.Headers.Location = $"{Path}/{id:D}";
            await ctx.Response.WriteAsJsonAsync(new { id, state = "discovered" }, ct);
        }, TenantPermission.IntegrationsInstall, "INSTALL_REQUEST_UNAVAILABLE");
    }
}
