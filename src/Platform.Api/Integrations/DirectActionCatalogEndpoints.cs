using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;
using Platform.Api.Crm;
using Platform.Api.Identity;
using Platform.Api.Operations;
using Platform.Infrastructure.Integrations;

namespace Platform.Api.Integrations;

internal static class DirectActionCatalogEndpoints
{
    private const string Scope = "integrations.install";
    private static Task Error(HttpContext c, int status, string reason) => OperationalErrors.WriteProblemAsync(c, status, reason, c.RequestAborted);

    internal static void MapDirectActionCatalogEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var routes = endpoints.MapGroup("/api/v1/integrations/connections/{id}/action-catalog/{version}")
            .RequireAuthorization().WithMetadata(new RequireAccessToken());
        routes.AddEndpointFilter(async (invocation, next) =>
        {
            if (TenantAuthorization.HasScope(invocation.HttpContext.User, Scope)) return await next(invocation);
            await Error(invocation.HttpContext, 403, "INSUFFICIENT_SCOPE");
            return Results.Empty;
        });
        routes.MapGet("", ReadAsync);
        routes.MapPut("", PutAsync);
        var v2 = endpoints.MapGroup("/api/v2/integrations/connections/{id}/action-catalog/{version}")
            .RequireAuthorization().WithMetadata(new RequireAccessToken());
        v2.AddEndpointFilter(async (invocation,next) =>
        {
            if (TenantAuthorization.HasScope(invocation.HttpContext.User,Scope)) return await next(invocation);
            await Error(invocation.HttpContext,403,"INSUFFICIENT_SCOPE"); return Results.Empty;
        });
        v2.MapGet("",ReadV2Async);v2.MapPut("",PutV2Async);
        var v3 = endpoints.MapGroup("/api/v3/integrations/connections/{id}/action-catalog/{version}")
            .RequireAuthorization().WithMetadata(new RequireAccessToken());
        v3.AddEndpointFilter(async (invocation,next) =>
        {
            if (TenantAuthorization.HasScope(invocation.HttpContext.User,Scope)) return await next(invocation);
            await Error(invocation.HttpContext,403,"INSUFFICIENT_SCOPE"); return Results.Empty;
        });
        v3.MapGet("",ReadV3Async); v3.MapPut("",PutV3Async);

    }

    private sealed record Entry(string Method, string Path, int SchemaVersion, string EmailPointer, JsonElement InputSchema, JsonElement OutputSchema);

    private static Entry? Parse(byte[] body, int version)
    {
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 6 ||
                !root.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("schemaVersion", out var ver) || !ver.TryGetInt32(out var requested) || requested != version ||
                !root.TryGetProperty("emailPointer", out var pointer) || pointer.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("inputSchema", out var input) || input.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("outputSchema", out var output) || output.ValueKind != JsonValueKind.Object) return null;
            var verb = method.GetString()!; var relative = path.GetString()!; var ptr = pointer.GetString()!;
            if (verb is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE") || !SafePath(relative) ||
                !DirectEventSchemaPolicy.IsValid(Encoding.UTF8.GetBytes(input.GetRawText()), ptr) ||
                !DirectEventSchemaPolicy.IsValid(Encoding.UTF8.GetBytes(output.GetRawText()), ptr)) return null;
            return new(verb, relative, version, ptr, input.Clone(), output.Clone());
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private sealed record Capability(string DeliveryGuarantee, string CompletionGuarantee,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DedupRetentionSeconds);
    private sealed record EntryV2(string Method,string Path,int SchemaVersion,string EmailPointer,JsonElement InputSchema,JsonElement OutputSchema,Capability DeliveryCapability);
    private static EntryV2? ParseV2(byte[] body,int version)
    {
        try
        {
            using var doc=JsonDocument.Parse(body,new JsonDocumentOptions {AllowDuplicateProperties=false});var root=doc.RootElement;
            if(root.ValueKind!=JsonValueKind.Object) return null;
            var fields=root.EnumerateObject().Where(p=>p.Name!="deliveryCapability").ToDictionary(p=>p.Name,p=>p.Value);
            var basic=Parse(JsonSerializer.SerializeToUtf8Bytes(fields),version);if(basic is null)return null;
            var delivery="unverified";var completion="unverified";int? retention=null;
            if(root.TryGetProperty("deliveryCapability",out var capability))
            {
                if(capability.ValueKind!=JsonValueKind.Object || capability.EnumerateObject().Any(p=>p.Name is not ("deliveryGuarantee" or "completionGuarantee" or "dedupRetentionSeconds")))return null;
                if(capability.TryGetProperty("deliveryGuarantee",out var d)) {if(d.ValueKind!=JsonValueKind.String)return null;delivery=d.GetString()!;}
                if(capability.TryGetProperty("completionGuarantee",out var c)) {if(c.ValueKind!=JsonValueKind.String)return null;completion=c.GetString()!;}
                if(capability.TryGetProperty("dedupRetentionSeconds",out var r)) {if(!r.TryGetInt32(out var n))return null;retention=n;}
            }
            if(delivery is not ("unverified" or "receiver_idempotent") || completion is not ("unverified" or "synchronous_effect") ||
                (delivery=="unverified" && retention.HasValue) || (delivery=="receiver_idempotent" && retention is not (>=86400 and <=31536000)))return null;
            return new(basic.Method,basic.Path,basic.SchemaVersion,basic.EmailPointer,basic.InputSchema,basic.OutputSchema,new(delivery,completion,retention));
        }
        catch(JsonException) {return null;}
        catch(InvalidOperationException) {return null;}
        catch(ArgumentException) {return null;}
    }

    private sealed record PermanentCapability(string Mode, string CompletionGuarantee);
    private sealed record EntryV3(string Method, string Path, int SchemaVersion, string EmailPointer, JsonElement InputSchema, JsonElement OutputSchema, PermanentCapability DeliveryCapability);
    private static EntryV3? ParseV3(byte[] body, int version)
    {
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("deliveryCapability", out var cap) || cap.ValueKind != JsonValueKind.Object ||
                cap.EnumerateObject().Any(p => p.Name is not ("mode" or "completionGuarantee")) ||
                !cap.TryGetProperty("mode", out var mode) || mode.ValueKind != JsonValueKind.String || mode.GetString() != "receiver_permanent_dedup_v1") return null;
            var completion = "unverified";
            if (cap.TryGetProperty("completionGuarantee", out var value)) { if (value.ValueKind != JsonValueKind.String) return null; completion = value.GetString()!; }
            if (completion is not ("unverified" or "synchronous_effect")) return null;
            var fields = root.EnumerateObject().Where(p => p.Name != "deliveryCapability").ToDictionary(p => p.Name, p => p.Value);
            var basic = Parse(JsonSerializer.SerializeToUtf8Bytes(fields), version);
            return basic is null ? null : new(basic.Method,basic.Path,basic.SchemaVersion,basic.EmailPointer,basic.InputSchema,basic.OutputSchema,new("receiver_permanent_dedup_v1",completion));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { return null; }
    }

    private static bool SafePath(string path) => path.Length is >= 1 and <= 2048 && path[0] == '/' &&
        !path.Contains("//", StringComparison.Ordinal) &&
        path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or '~') &&
        path.Split('/').All(segment => segment is not ("." or ".."));

    private static bool Route(string id, string version, out Guid connection, out int number)
    {
        number = 0;
        return Guid.TryParseExact(id, "D", out connection) && int.TryParse(version, out number) && number is >= 1 and <= 999999999 && version == number.ToString();
    }

    private static async Task PutAsync(HttpContext context, IConfiguration config, string id, string version)
    {
        var body = await ContactEndpoints.ReadAuthorizedBodyAsync(context, config, TenantPermission.IntegrationsInstall, 163840);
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
            await using var cmd = new NpgsqlCommand("SELECT * FROM platform.put_direct_action_catalog($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)", db, tx);
            foreach (object v in new object[] { tenant, connection, expected, number, entry.Method, entry.Path, entry.EmailPointer }) cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = entry.InputSchema.GetRawText() });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = entry.OutputSchema.GetRawText() });
            foreach (object v in new object[] { context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value, context.TraceIdentifier }) cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            string status; long newVersion = 0;
            await using (var reader = await cmd.ExecuteReaderAsync(context.RequestAborted))
            {
                if (!await reader.ReadAsync(context.RequestAborted)) { await Error(context, 503, "ACTION_CATALOG_UNAVAILABLE"); return; }
                status = reader.GetString(0); if (!reader.IsDBNull(1)) newVersion = reader.GetInt64(1);
            }
            if (status == "not_found") { await Error(context, 404, "NOT_FOUND"); return; }
            if (status == "stale") { await Error(context, 412, "VERSION_CONFLICT"); return; }
            if (status == "conflict") { await Error(context, 409, "ACTION_CATALOG_VERSION_CONFLICT"); return; }
            if (status != "created" || newVersion < 1) { await Error(context, 503, "ACTION_CATALOG_UNAVAILABLE"); return; }
            await commit();
            context.Response.StatusCode = 201;
            context.Response.Headers.ETag = MembershipPreconditions.Format(newVersion);
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(entry, context.RequestAborted);
        }, TenantPermission.IntegrationsInstall, "ACTION_CATALOG_UNAVAILABLE");
    }

    private static async Task ReadAsync(HttpContext context, IConfiguration config, string id, string version)
    {
        if (!Route(id, version, out var connection, out var number)) { await Error(context, 400, "REQUEST_INVALID"); return; }
        await TenantEndpointTransaction.RunAsync(context, config, false, async (db, tx, tenant, commit) =>
        {
            await using var cmd = new NpgsqlCommand("SELECT * FROM platform.read_direct_action_catalog($1,$2,$3,$4,$5)", db, tx);
            foreach (object v in new object[] { tenant, connection, number, context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value }) cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            Entry? entry = null;
            await using (var reader = await cmd.ExecuteReaderAsync(context.RequestAborted))
            {
                if (await reader.ReadAsync(context.RequestAborted))
                {
                    using var input = JsonDocument.Parse(reader.GetString(4)); using var output = JsonDocument.Parse(reader.GetString(5));
                    entry = new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), input.RootElement.Clone(), output.RootElement.Clone());
                }
            }
            if (entry is null) { await Error(context, 404, "NOT_FOUND"); return; }
            await commit();
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(entry, context.RequestAborted);
        }, TenantPermission.IntegrationsInstall, "ACTION_CATALOG_UNAVAILABLE");
    }
    private static async Task PutV2Async(HttpContext context, IConfiguration config, string id, string version)
    {
        var body = await ContactEndpoints.ReadAuthorizedBodyAsync(context, config, TenantPermission.IntegrationsInstall, 163840);
        if (body is null) return;
        if (!Route(id, version, out var connection, out var number) || ParseV2(body, number) is not {} entry)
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
            await using var cmd = new NpgsqlCommand("SELECT * FROM platform.put_direct_action_catalog_v2($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15)", db, tx);
            foreach (object v in new object[] { tenant, connection, expected, number, entry.Method, entry.Path, entry.EmailPointer }) cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = entry.InputSchema.GetRawText() });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = entry.OutputSchema.GetRawText() });
            cmd.Parameters.AddWithValue(entry.DeliveryCapability.DeliveryGuarantee);
            cmd.Parameters.AddWithValue(entry.DeliveryCapability.CompletionGuarantee);
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType=NpgsqlDbType.Integer, Value=(object?)entry.DeliveryCapability.DedupRetentionSeconds ?? DBNull.Value });
            foreach (object v in new object[] { context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value, context.TraceIdentifier }) cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            string status; long newVersion = 0;
            await using (var reader = await cmd.ExecuteReaderAsync(context.RequestAborted))
            {
                if (!await reader.ReadAsync(context.RequestAborted)) { await Error(context, 503, "ACTION_CATALOG_UNAVAILABLE"); return; }
                status = reader.GetString(0); if (!reader.IsDBNull(1)) newVersion = reader.GetInt64(1);
            }
            if (status == "not_found") { await Error(context, 404, "NOT_FOUND"); return; }
            if (status == "stale") { await Error(context, 412, "VERSION_CONFLICT"); return; }
            if (status == "conflict") { await Error(context, 409, "ACTION_CATALOG_VERSION_CONFLICT"); return; }
            if (status != "created" || newVersion < 1) { await Error(context, 503, "ACTION_CATALOG_UNAVAILABLE"); return; }
            await commit();
            context.Response.StatusCode = 201;
            context.Response.Headers.ETag = MembershipPreconditions.Format(newVersion);
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(entry, context.RequestAborted);
        }, TenantPermission.IntegrationsInstall, "ACTION_CATALOG_UNAVAILABLE");
    }

    private static async Task ReadV2Async(HttpContext context, IConfiguration config, string id, string version)
    {
        if (!Route(id, version, out var connection, out var number)) { await Error(context, 400, "REQUEST_INVALID"); return; }
        await TenantEndpointTransaction.RunAsync(context, config, false, async (db, tx, tenant, commit) =>
        {
            await using var cmd = new NpgsqlCommand("SELECT * FROM platform.read_direct_action_catalog_v2($1,$2,$3,$4,$5)", db, tx);
            foreach (object v in new object[] { tenant, connection, number, context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value }) cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            EntryV2? entry = null;
            await using (var reader = await cmd.ExecuteReaderAsync(context.RequestAborted))
            {
                if (await reader.ReadAsync(context.RequestAborted))
                {
                    using var input = JsonDocument.Parse(reader.GetString(4)); using var output = JsonDocument.Parse(reader.GetString(5));
                    entry = new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), input.RootElement.Clone(), output.RootElement.Clone(),new(reader.GetString(6),reader.GetString(7),reader.IsDBNull(8)?null:reader.GetInt32(8)));
                }
            }
            if (entry is null) { await Error(context, 404, "NOT_FOUND"); return; }
            await commit();
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(entry, context.RequestAborted);
        }, TenantPermission.IntegrationsInstall, "ACTION_CATALOG_UNAVAILABLE");
    }
    private static async Task PutV3Async(HttpContext context, IConfiguration config, string id, string version)
    {
        var body = await ContactEndpoints.ReadAuthorizedBodyAsync(context, config, TenantPermission.IntegrationsInstall, 163840);
        if (body is null) return;
        if (!Route(id, version, out var connection, out var number) || ParseV3(body, number) is not {} entry)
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
            await using var cmd = new NpgsqlCommand("SELECT * FROM platform.put_direct_action_catalog_v3($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15)", db, tx);
            foreach (object v in new object[] { tenant, connection, expected, number, entry.Method, entry.Path, entry.EmailPointer }) cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = entry.InputSchema.GetRawText() });
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = entry.OutputSchema.GetRawText() });
            cmd.Parameters.AddWithValue("unverified");
            cmd.Parameters.AddWithValue(entry.DeliveryCapability.CompletionGuarantee);
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType=NpgsqlDbType.Integer, Value=DBNull.Value });
            foreach (object v in new object[] { context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value, context.TraceIdentifier }) cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            string status; long newVersion = 0;
            await using (var reader = await cmd.ExecuteReaderAsync(context.RequestAborted))
            {
                if (!await reader.ReadAsync(context.RequestAborted)) { await Error(context, 503, "ACTION_CATALOG_UNAVAILABLE"); return; }
                status = reader.GetString(0); if (!reader.IsDBNull(1)) newVersion = reader.GetInt64(1);
            }
            if (status == "not_found") { await Error(context, 404, "NOT_FOUND"); return; }
            if (status == "stale") { await Error(context, 412, "VERSION_CONFLICT"); return; }
            if (status == "conflict") { await Error(context, 409, "ACTION_CATALOG_VERSION_CONFLICT"); return; }
            if (status != "created" || newVersion < 1) { await Error(context, 503, "ACTION_CATALOG_UNAVAILABLE"); return; }
            await commit();
            context.Response.StatusCode = 201;
            context.Response.Headers.ETag = MembershipPreconditions.Format(newVersion);
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(entry, context.RequestAborted);
        }, TenantPermission.IntegrationsInstall, "ACTION_CATALOG_UNAVAILABLE");
    }

    private static async Task ReadV3Async(HttpContext context, IConfiguration config, string id, string version)
    {
        if (!Route(id, version, out var connection, out var number)) { await Error(context, 400, "REQUEST_INVALID"); return; }
        await TenantEndpointTransaction.RunAsync(context, config, false, async (db, tx, tenant, commit) =>
        {
            await using var cmd = new NpgsqlCommand("SELECT * FROM platform.read_direct_action_catalog_v3($1,$2,$3,$4,$5)", db, tx);
            foreach (object v in new object[] { tenant, connection, number, context.User.FindFirst("iss")!.Value, context.User.FindFirst("sub")!.Value }) cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            EntryV3? entry = null;
            await using (var reader = await cmd.ExecuteReaderAsync(context.RequestAborted))
            {
                if (await reader.ReadAsync(context.RequestAborted))
                {
                    using var input = JsonDocument.Parse(reader.GetString(4)); using var output = JsonDocument.Parse(reader.GetString(5));
                    entry = new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), input.RootElement.Clone(), output.RootElement.Clone(),new("receiver_permanent_dedup_v1",reader.GetString(7)));
                }
            }
            if (entry is null) { await Error(context, 404, "NOT_FOUND"); return; }
            await commit();
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(entry, context.RequestAborted);
        }, TenantPermission.IntegrationsInstall, "ACTION_CATALOG_UNAVAILABLE");
    }
}
