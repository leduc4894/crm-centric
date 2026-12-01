using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Platform.Api.Crm;
using Platform.Api.Identity;
using Platform.Api.Operations;
using Platform.Infrastructure.Integrations;

namespace Platform.Api.Integrations;

internal static partial class InstallationEndpoints
{
    private static Task Error(HttpContext ctx, int status, string reason) =>
        OperationalErrors.WriteProblemAsync(ctx, status, reason, ctx.RequestAborted);

    private static void Actor(NpgsqlCommand command, HttpContext ctx)
    {
        command.Parameters.AddWithValue("iss", ctx.User.FindFirst("iss")!.Value);
        command.Parameters.AddWithValue("sub", ctx.User.FindFirst("sub")!.Value);
    }

    private static async Task<List<(long Revision, JsonElement Detail)>> ReadAsync(HttpContext ctx, NpgsqlConnection db,
        NpgsqlTransaction tx, Guid tenant, Guid? id, Guid? after, int limit)
    {
        await using var command = new NpgsqlCommand(
            "SELECT revision, detail FROM platform.installation_details(@t,@i,@after,@limit,@iss,@sub)", db, tx);
        command.Parameters.AddWithValue("t", tenant);
        command.Parameters.AddWithValue("i", NpgsqlDbType.Uuid, (object?)id ?? DBNull.Value);
        command.Parameters.AddWithValue("after", NpgsqlDbType.Uuid, (object?)after ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        Actor(command, ctx);
        await using var rows = await command.ExecuteReaderAsync(ctx.RequestAborted);
        var items = new List<(long, JsonElement)>();
        while (await rows.ReadAsync(ctx.RequestAborted))
        {
            if (rows.IsDBNull(1)) throw new InvalidDataException("Historical installation requires classification");
            using var doc = JsonDocument.Parse(rows.GetString(1));
            items.Add((rows.GetInt64(0), doc.RootElement.Clone()));
        }
        return items;
    }

    private static Task DetailAsync(HttpContext ctx, IConfiguration config, Guid id) =>
        TenantEndpointTransaction.RunAsync(ctx, config, false, async (db, tx, tenant, commit) =>
        {
            var rows = await ReadAsync(ctx, db, tx, tenant, id, null, 1);
            if (rows.Count == 0) { await Error(ctx, 404, "NOT_FOUND"); return; }
            await commit();
            ctx.Response.Headers.ETag = MembershipPreconditions.Format(rows[0].Revision);
            await ctx.Response.WriteAsJsonAsync(rows[0].Detail, ctx.RequestAborted);
        }, TenantPermission.IntegrationsInstall, "INSTALL_REQUEST_UNAVAILABLE");

    private static Task ListAsync(HttpContext ctx, IConfiguration config) =>
        TenantEndpointTransaction.RunAsync(ctx, config, false, async (db, tx, tenant, commit) =>
        {
            var query = ctx.Request.Query;
            var limit = 20;
            if (query.Any(q => q.Key is not ("limit" or "cursor") || q.Value.Count != 1) ||
                query.TryGetValue("limit", out var value) && (!int.TryParse(value[0], NumberStyles.None,
                    CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 100))
            { await Error(ctx, 400, "REQUEST_INVALID"); return; }
            if (!CrmCollectionCursor.TryCreate(config, out var signer))
            { await Error(ctx, 503, "CRM_CURSOR_UNAVAILABLE"); return; }
            Guid? after = null;
            if (query.TryGetValue("cursor", out var token))
            {
                if (!signer!.TryDecode(token[0]!, tenant, "installations", null, out var anchor))
                { await Error(ctx, 400, "CURSOR_INVALID"); return; }
                after = anchor;
            }
            var rows = await ReadAsync(ctx, db, tx, tenant, null, after, limit + 1);
            string? nextCursor = null;
            if (rows.Count > limit)
            {
                rows.RemoveAt(limit);
                nextCursor = signer!.Encode(tenant, "installations", null, rows[^1].Detail.GetProperty("id").GetGuid());
            }
            await commit();
            await ctx.Response.WriteAsJsonAsync(new { items = rows.Select(r => r.Detail), nextCursor }, ctx.RequestAborted);
        }, TenantPermission.IntegrationsInstall, "INSTALL_REQUEST_UNAVAILABLE");

    private static async Task ConditionalAsync(HttpContext ctx, IConfiguration config, Guid id)
    {
        long? patchRevision = null;
        Guid selectedTenant = default;
        await TenantEndpointTransaction.RunAsync(ctx, config, true, async (db, tx, tenant, commit) =>
        {
            await using var command = new NpgsqlCommand("SELECT platform.installation_precondition(@t,@i,@iss,@sub)", db, tx);
            command.Parameters.AddWithValue("t", tenant);
            command.Parameters.AddWithValue("i", id);
            Actor(command, ctx);
            if (await command.ExecuteScalarAsync(ctx.RequestAborted) is not long current)
            { await Error(ctx, 404, "NOT_FOUND"); return; }
            var precondition = MembershipPreconditions.Parse(ctx.Request.Headers.IfMatch, out var expected);
            if (precondition == MembershipPreconditionResult.Missing) { await Error(ctx, 428, "PRECONDITION_REQUIRED"); return; }
            if (precondition == MembershipPreconditionResult.Invalid) { await Error(ctx, 400, "PRECONDITION_INVALID"); return; }
            if (current != expected) { await Error(ctx, 412, "VERSION_CONFLICT"); return; }
            if (!HttpMethods.IsDelete(ctx.Request.Method))
            {
                var row = (await ReadAsync(ctx, db, tx, tenant, id, null, 1)).Single();
                if (row.Detail.GetProperty("state").GetString() is "discovered" or "discovery_failed" or "uninstalled")
                    await Error(ctx, 409, "INSTALLATION_STATE_INVALID");
                else if (HttpMethods.IsPatch(ctx.Request.Method))
                {
                    await commit();
                    patchRevision = expected;
                    selectedTenant = tenant;
                }
                else
                    await Error(ctx, 503, "PUBLISHER_TRUST_UNAVAILABLE");
                return;
            }
            command.CommandText = "SELECT platform.uninstall_with_revision(@t,@i,@v,@iss,@sub,@c)";
            command.Parameters.AddWithValue("v", expected);
            command.Parameters.AddWithValue("c", ctx.TraceIdentifier);
            if (await command.ExecuteScalarAsync(ctx.RequestAborted) is not true)
            { await Error(ctx, 412, "VERSION_CONFLICT"); return; }
            await commit();
            ctx.Response.StatusCode = 204;
        }, TenantPermission.IntegrationsInstall, "INSTALL_REQUEST_UNAVAILABLE");

        if (patchRevision is not long revision) return;
        var body = await ContactEndpoints.ReadAuthorizedBodyAsync(ctx, config, TenantPermission.IntegrationsInstall);
        if (body is null) return;
        var state = RequestedState(body);
        if (state is null) { await Error(ctx, 400, "REQUEST_INVALID"); return; }

        if (state == "active")
        {
            if (config["Integrations:ServiceRole"] != "approval-verifier")
            { await Error(ctx, 503, "PUBLISHER_TRUST_UNAVAILABLE"); return; }
            ApprovalResult result;
            try
            {
                result = await ctx.RequestServices.GetRequiredService<ApprovalVerifier>().ReopenAsync(selectedTenant, id, revision,
                    ctx.User.FindFirst("iss")!.Value, ctx.User.FindFirst("sub")!.Value, Guid.Parse(ctx.TraceIdentifier), ctx.RequestAborted);
            }
            catch (Exception error) when (error is NpgsqlException or TimeoutException or InvalidDataException)
            { await Error(ctx, 503, "INSTALL_REQUEST_UNAVAILABLE"); return; }
            if (result.Detail is not {} detail || result.Revision is not long committed)
            {
                var status = result.Reason switch { "NOT_FOUND" => 404, "VERSION_CONFLICT" => 412, "INSTALLATION_STATE_INVALID" => 409, _ => 503 };
                await Error(ctx, status, result.Reason);
                return;
            }
            ctx.Response.Headers.ETag = MembershipPreconditions.Format(committed);
            await ctx.Response.WriteAsJsonAsync(detail, ctx.RequestAborted);
            return;
        }

        await TenantEndpointTransaction.RunAsync(ctx, config, true, async (db, tx, tenant, commit) =>
        {
            await using var change = new NpgsqlCommand("SELECT platform.disable_installation(@t,@i,@v,@iss,@sub,@c)", db, tx);
            change.Parameters.AddWithValue("t", tenant);
            change.Parameters.AddWithValue("i", id);
            change.Parameters.AddWithValue("v", revision);
            change.Parameters.AddWithValue("c", ctx.TraceIdentifier);
            Actor(change, ctx);
            var reason = (string?)await change.ExecuteScalarAsync(ctx.RequestAborted);
            if (reason != "DISABLED")
            {
                await tx.RollbackAsync(ctx.RequestAborted);
                var status = reason switch { "NOT_FOUND" => 404, "VERSION_CONFLICT" => 412, "INSTALLATION_STATE_INVALID" => 409, _ => 503 };
                await Error(ctx, status, status == 503 ? "INSTALL_REQUEST_UNAVAILABLE" : reason!);
                return;
            }
            var row = (await ReadAsync(ctx, db, tx, tenant, id, null, 1)).Single();
            await commit();
            ctx.Response.Headers.ETag = MembershipPreconditions.Format(row.Revision);
            await ctx.Response.WriteAsJsonAsync(row.Detail, ctx.RequestAborted);
        }, TenantPermission.IntegrationsInstall, "INSTALL_REQUEST_UNAVAILABLE");
    }

    private static string? RequestedState(byte[] body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            var properties = json.RootElement.EnumerateObject();
            if (!properties.MoveNext() || !properties.Current.NameEquals("state"u8)) return null;
            var value = properties.Current.Value;
            if (properties.MoveNext() || value.ValueKind != JsonValueKind.String) return null;
            return value.ValueEquals("disabled"u8) ? "disabled" : value.ValueEquals("active"u8) ? "active" : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }
}
