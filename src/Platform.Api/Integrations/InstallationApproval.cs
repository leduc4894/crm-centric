using System.Text.Json;
using Npgsql;
using Platform.Api.Crm;
using Platform.Api.Identity;
using Platform.Infrastructure.Integrations;

namespace Platform.Api.Integrations;

internal static partial class InstallationEndpoints
{
    internal static void MapApprovalVerifier(this IEndpointRouteBuilder endpoints, string? protocol)
    {
        if (protocol is not ("enabled" or "read-only")) return;
        var route = endpoints.MapGroup(Path).RequireAuthorization().WithMetadata(new RequireAccessToken());
        if (protocol == "enabled")
        {
            route.MapPost("/{id:guid}/approvals", ApproveAsync);
            route.MapPatch("/{id:guid}", ConditionalAsync);
        }
        else
        {
            route.MapPost("/{id:guid}/approvals", PausedAsync);
            route.MapPatch("/{id:guid}", PausedAsync);
        }
    }

    private static async Task ApproveAsync(HttpContext ctx, IConfiguration config, Guid id)
    {
        var ct = ctx.RequestAborted;
        long revision = 0;
        Guid tenant = default;
        async Task<bool> CheckAsync()
        {
            var read = false;
            (long Revision, bool Eligible)? status = null;
            await TenantEndpointTransaction.RunAsync(ctx, config, false, async (connection, tx, selected, commit) =>
            {
                await using var command = new NpgsqlCommand("SELECT * FROM platform.installation_approval_status(@t,@i,@iss,@sub)", connection, tx);
                command.Parameters.AddWithValue("t", selected);
                command.Parameters.AddWithValue("i", id);
                Actor(command, ctx);
                await using (var row = await command.ExecuteReaderAsync(ct))
                {
                    if (await row.ReadAsync(ct)) status = (row.GetInt64(0), row.GetBoolean(1));
                }
                await commit();
                tenant = selected;
                read = true;
            }, TenantPermission.IntegrationsInstall, "INSTALL_REQUEST_UNAVAILABLE");
            if (!read) return false;
            if (status is not {} current) { await Error(ctx, 404, "NOT_FOUND"); return false; }
            var precondition = MembershipPreconditions.Parse(ctx.Request.Headers.IfMatch, out revision);
            if (precondition == MembershipPreconditionResult.Missing) { await Error(ctx, 428, "PRECONDITION_REQUIRED"); return false; }
            if (precondition == MembershipPreconditionResult.Invalid) { await Error(ctx, 400, "PRECONDITION_INVALID"); return false; }
            if (current.Revision != revision) { await Error(ctx, 412, "VERSION_CONFLICT"); return false; }
            if (!current.Eligible) { await Error(ctx, 409, "INSTALLATION_STATE_INVALID"); return false; }
            return true;
        }
        if (!await CheckAsync()) return;
        var body = await ContactEndpoints.ReadAuthorizedBodyAsync(ctx, config, TenantPermission.IntegrationsInstall);
        if (body is null) return;
        if (ParseApproval(body) is not {} input) { await Error(ctx, 400, "REQUEST_INVALID"); return; }
        ApprovalResult result;
        try
        {
            var verifier = ctx.RequestServices.GetRequiredService<ApprovalVerifier>();
            result = await verifier.ApproveAsync(tenant, id, revision, ctx.User.FindFirst("iss")!.Value,
                ctx.User.FindFirst("sub")!.Value, input.Hash, input.Grants, Guid.Parse(ctx.TraceIdentifier), ct);
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or InvalidDataException)
        {
            await Error(ctx, 503, "INSTALL_REQUEST_UNAVAILABLE");
            return;
        }
        if (result.Detail is {} detail)
        {
            ctx.Response.Headers.ETag = MembershipPreconditions.Format(checked(revision + 1));
            await ctx.Response.WriteAsJsonAsync(detail, ct);
            return;
        }
        if (result.Reason == "PUBLISHER_TRUST_UNAVAILABLE" && !await CheckAsync()) return;
        var status = result.Reason switch
        {
            "VERSION_CONFLICT" => 412, "NOT_FOUND" => 404, "TENANT_ACCESS_DENIED" => 403,
            "INSTALLATION_SCOPE_DENIED" or "INSTALLATION_STATE_INVALID" or "INSTALLATION_SNAPSHOT_MISMATCH" => 409,
            _ => 503
        };
        await Error(ctx, status, result.Reason);
    }

    private static (byte[] Hash, string[] Grants)? ParseApproval(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
                !root.TryGetProperty("manifestHash", out var h) || h.ValueKind != JsonValueKind.String ||
                h.GetString() is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigitLower) ||
                !root.TryGetProperty("grantedScopes", out var g) || g.ValueKind != JsonValueKind.Array) return null;
            var scopes = new List<string>();
            var unique = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in g.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: >= 1 and <= 128 } scope ||
                    !char.IsAsciiLetterLower(scope[0]) || !scope.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') ||
                    !unique.Add(scope)) return null;
                scopes.Add(scope);
            }
            return (Convert.FromHexString(hash), scopes.ToArray());
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }
}
