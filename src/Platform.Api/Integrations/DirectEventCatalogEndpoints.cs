using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Platform.Api.Crm;
using Platform.Api.Identity;
using Platform.Api.Operations;
using Platform.Infrastructure.Integrations;

namespace Platform.Api.Integrations;

internal static class DirectEventCatalogEndpoints
{
    private const string Scope = "integrations.install";
    private static Task Error(HttpContext c, int status, string reason) => OperationalErrors.WriteProblemAsync(c, status, reason, c.RequestAborted);

    internal static void MapDirectEventCatalogEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var routes = endpoints.MapGroup("/api/v1/integrations/connections/{id}/event-catalog/{version}")
            .RequireAuthorization().WithMetadata(new RequireAccessToken());
        routes.AddEndpointFilter(async (invocation, next) =>
        {
            if (TenantAuthorization.HasScope(invocation.HttpContext.User, Scope)) return await next(invocation);
            await Error(invocation.HttpContext, 403, "INSUFFICIENT_SCOPE");
            return Results.Empty;
        });
        routes.MapGet("", ReadAsync);
        routes.MapPut("", PutAsync);
    }

    private sealed record Entry(string Source, string Type, int SchemaVersion, string EmailPointer, JsonElement DataSchema);

    private static Entry? Parse(byte[] body, int version)
    {
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 5 ||
                !root.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("schemaVersion", out var ver) || !ver.TryGetInt32(out var requested) || requested != version ||
                !root.TryGetProperty("emailPointer", out var pointer) || pointer.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("dataSchema", out var schema) || schema.ValueKind != JsonValueKind.Object) return null;
            var src = source.GetString()!; var typ = type.GetString()!; var ptr = pointer.GetString()!;
            if (src.Length is < 1 or > 2048 || typ.Length is < 1 or > 512 ||
                src.Any(char.IsControl) || typ.Any(char.IsControl) ||
                !DirectEventSchemaPolicy.IsValid(Encoding.UTF8.GetBytes(schema.GetRawText()), ptr)) return null;
            return new(src, typ, version, ptr, schema.Clone());
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static bool Route(string id, string version, out Guid connection, out int number)
    {
        number = 0;
        return Guid.TryParseExact(id, "D", out connection) && int.TryParse(version, out number) && number is >= 1 and <= 999999999 && version == number.ToString();
    }

    private static async Task PutAsync(HttpContext context, IConfiguration config, string id, string version)
    {
        var body = await ContactEndpoints.ReadAuthorizedBodyAsync(context, config, TenantPermission.IntegrationsInstall, 98304);
        if (body is null) return;
        if (!Route(id, version, out var connection, out var number) || Parse(body, number) is not {} entry)
        { await Error(context, 400, "REQUEST_INVALID"); return; }
        await TenantEndpointTransaction.RunAsync(context, config, true, async (db, tx, tenant, commit) =>
        {
            var current = await DirectConnectionStore.ReadAsync(db, tx, tenant, connection, context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value, context.RequestAborted);
            if (current is null) { await Error(context, 404, "NOT_FOUND"); return; }
            var precondition = MembershipPreconditions.Parse(context.Request.Headers.IfMatch, out var expected);
            if (precondition != MembershipPreconditionResult.Valid)
            {
                await Error(context, precondition == MembershipPreconditionResult.Missing ? 428 : 400,
                    precondition == MembershipPreconditionResult.Missing ? "PRECONDITION_REQUIRED" : "PRECONDITION_INVALID"); return;
            }
            await using var cmd = new NpgsqlCommand("SELECT * FROM platform.put_direct_event_catalog($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)", db, tx);
            foreach (object v in new object[] { tenant, connection, expected, number, entry.Source, entry.Type, entry.EmailPointer }) cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = entry.DataSchema.GetRawText() });
            foreach (object v in new object[] { context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value, context.TraceIdentifier }) cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            string status; long newVersion = 0;
            await using (var reader = await cmd.ExecuteReaderAsync(context.RequestAborted))
            {
                if (!await reader.ReadAsync(context.RequestAborted)) { await Error(context, 503, "EVENT_CATALOG_UNAVAILABLE"); return; }
                status = reader.GetString(0); if (!reader.IsDBNull(1)) newVersion = reader.GetInt64(1);
            }
            if (status == "not_found") { await Error(context, 404, "NOT_FOUND"); return; }
            if (status == "stale") { await Error(context, 412, "VERSION_CONFLICT"); return; }
            if (status == "conflict") { await Error(context, 409, "EVENT_CATALOG_VERSION_CONFLICT"); return; }
            if (status != "created" || newVersion < 1) { await Error(context, 503, "EVENT_CATALOG_UNAVAILABLE"); return; }
            await commit();
            context.Response.StatusCode = 201;
            context.Response.Headers.ETag = MembershipPreconditions.Format(newVersion);
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(entry, context.RequestAborted);
        }, TenantPermission.IntegrationsInstall, "EVENT_CATALOG_UNAVAILABLE");
    }

    private static async Task ReadAsync(HttpContext context, IConfiguration config, string id, string version)
    {
        if (!Route(id, version, out var connection, out var number)) { await Error(context, 400, "REQUEST_INVALID"); return; }
        await TenantEndpointTransaction.RunAsync(context, config, false, async (db, tx, tenant, commit) =>
        {
            await using var cmd = new NpgsqlCommand("SELECT * FROM platform.read_direct_event_catalog($1,$2,$3,$4,$5)", db, tx);
            foreach (object v in new object[] { tenant, connection, number, context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value }) cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            Entry? entry = null;
            await using (var reader = await cmd.ExecuteReaderAsync(context.RequestAborted))
            {
                if (await reader.ReadAsync(context.RequestAborted))
                {
                    using var doc = JsonDocument.Parse(reader.GetString(4));
                    entry = new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), doc.RootElement.Clone());
                }
            }
            if (entry is null) { await Error(context, 404, "NOT_FOUND"); return; }
            await commit();
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(entry, context.RequestAborted);
        }, TenantPermission.IntegrationsInstall, "EVENT_CATALOG_UNAVAILABLE");
    }
}
