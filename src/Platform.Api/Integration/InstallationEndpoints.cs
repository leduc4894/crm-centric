using System.Net.Http.Headers;
using System.Text.Json;
using Npgsql;
using Platform.Api.Identity;
using Platform.Api.Operations;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Integration;

namespace Platform.Api.Integration;

public interface IInstallationAcceptanceStore
{
    Task<InstallationReceipt> CreateAsync(NpgsqlConnection connection, Guid tenantId, string issuer, string subject,
        Guid idempotencyKey, string canonicalManifestUrl, Guid correlationId, CancellationToken ct);
}

internal sealed class InstallationAcceptanceStore : IInstallationAcceptanceStore
{
    public Task<InstallationReceipt> CreateAsync(NpgsqlConnection connection, Guid tenantId, string issuer, string subject,
        Guid idempotencyKey, string canonicalManifestUrl, Guid correlationId, CancellationToken ct) =>
        InstallationStore.CreateAsync(connection, tenantId, issuer, subject, idempotencyKey, canonicalManifestUrl, correlationId, ct);
}

public static class InstallationEndpoints
{
    public static IEndpointRouteBuilder MapInstallationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/integrations/installations", CreateAsync)
            .RequireAuthorization().WithMetadata(new RequireInstallationAccessToken());
        endpoints.MapGet("/api/v1/integrations/installations/{id}", GetAsync)
            .RequireAuthorization().WithMetadata(new RequireInstallationAccessToken());
        return endpoints;
    }

    private static async Task GetAsync(HttpContext context, IConfiguration configuration, string id)
    {
        var scopes = context.User.FindAll("scope").ToArray();
        if (scopes.Length != 1 || !scopes[0].Value.Split(' ').Contains("integrations.install", StringComparer.Ordinal))
        { await Error(context, 403, "INSUFFICIENT_SCOPE"); return; }
        if (!Guid.TryParseExact(id, "D", out var installationId))
        { await Error(context, 404, "NOT_FOUND"); return; }
        await TenantEndpointTransaction.RunAsync(context, configuration, false, async (connection, transaction, tenant, _) =>
        {
            await using var command = new NpgsqlCommand("""
                SELECT i.phase,i.revision,i.failure_reason,i.failure_retryable,i.correlation_id,
                  s.module_id,s.version,s.manifest_hash,s.requested_scopes,s.requested_origins,s.schema_origins,t.schemas::text
                FROM platform.installations i
                LEFT JOIN LATERAL platform.get_installation_manifest_summary(@tenant,@id) s ON true
                LEFT JOIN LATERAL platform.get_installation_schema_summary(@tenant,@id) t ON true
                WHERE i.tenant_id=@tenant AND i.id=@id
                """, connection, transaction);
            command.Parameters.AddWithValue("tenant", tenant);
            command.Parameters.AddWithValue("id", installationId);
            await using var reader = await command.ExecuteReaderAsync(context.RequestAborted);
            if (!await reader.ReadAsync(context.RequestAborted))
            { await Error(context, 404, "NOT_FOUND"); return; }
            var phase = reader.GetString(0);
            var revision = reader.GetInt64(1);
            if (phase == "pending_approval" && !reader.IsDBNull(5) && !reader.IsDBNull(11))
            {
                var moduleId=reader.GetString(5);
                var version=reader.GetString(6);
                var manifestHash=reader.GetString(7);
                var requestedScopes=reader.GetFieldValue<string[]>(8);
                var requestedOrigins=reader.GetFieldValue<string[]>(9);
                var requestedSchemaOrigins=reader.GetFieldValue<string[]>(10);
                var schemas=JsonSerializer.Deserialize<JsonElement>(reader.GetString(11));
                context.Response.Headers.ETag=$"\"v{revision}\"";
                await context.Response.WriteAsJsonAsync(new { id=installationId,phase,revision,moduleId,version,manifestHash,requestedScopes,requestedSchemaOrigins,requestedOrigins,schemas,lastHealthAt=(string?)null },context.RequestAborted);
                return;
            }
            if (phase is "awaiting_egress_consent" or "fetching_schemas" && !reader.IsDBNull(5))
            {
                var moduleId = reader.GetString(5);
                var version = reader.GetString(6);
                var manifestHash = reader.GetString(7);
                var requestedScopes = reader.GetFieldValue<string[]>(8);
                var requestedOrigins = reader.GetFieldValue<string[]>(9);
                var requestedSchemaOrigins = reader.GetFieldValue<string[]>(10);
                context.Response.Headers.ETag = $"\"v{revision}\"";
                await context.Response.WriteAsJsonAsync(new { id = installationId, phase, revision, moduleId, version, manifestHash, requestedScopes, requestedSchemaOrigins, requestedOrigins, lastHealthAt = (string?)null }, context.RequestAborted);
                return;
            }
            if (phase is "uninstalled" or "failed" && !reader.IsDBNull(5))
            {
                var moduleId=reader.GetString(5);
                var version=reader.GetString(6);
                var manifestHash=reader.GetString(7);
                var requestedScopes=reader.GetFieldValue<string[]>(8);
                var requestedOrigins=reader.GetFieldValue<string[]>(9);
                var requestedSchemaOrigins=reader.GetFieldValue<string[]>(10);
                context.Response.Headers.ETag=$"\"v{revision}\"";
                if (phase=="uninstalled")
                {
                    if (reader.IsDBNull(11))
                        await context.Response.WriteAsJsonAsync(new { id=installationId,phase,revision,moduleId,version,manifestHash,requestedScopes,requestedSchemaOrigins,requestedOrigins,schemasVerified=false,lastHealthAt=(string?)null },context.RequestAborted);
                    else
                    {
                        var schemas=JsonSerializer.Deserialize<JsonElement>(reader.GetString(11));
                        await context.Response.WriteAsJsonAsync(new { id=installationId,phase,revision,moduleId,version,manifestHash,requestedScopes,requestedSchemaOrigins,requestedOrigins,schemasVerified=true,schemas,lastHealthAt=(string?)null },context.RequestAborted);
                    }
                    return;
                }
                if (!reader.IsDBNull(2) && !reader.IsDBNull(3))
                {
                    var reason=reader.GetString(2); var retryable=reader.GetBoolean(3); var correlationId=reader.GetGuid(4);
                    await context.Response.WriteAsJsonAsync(new { id=installationId,phase,revision,moduleId,version,manifestHash,requestedScopes,requestedSchemaOrigins,requestedOrigins,lastHealthAt=(string?)null,reason,retryable,correlationId },context.RequestAborted);
                    return;
                }
                await Error(context,503,"INSTALL_STATE_UNAVAILABLE"); return;
            }
            if (phase == "failed" && !reader.IsDBNull(2) && !reader.IsDBNull(3))
            {
                var reason = reader.GetString(2);
                var retryable = reader.GetBoolean(3);
                var correlationId = reader.GetGuid(4);
                context.Response.Headers.ETag = $"\"v{revision}\"";
                await context.Response.WriteAsJsonAsync(new { id = installationId, phase, revision, reason, correlationId, retryable }, context.RequestAborted);
                return;
            }
            if (phase is not ("pending_manifest" or "uninstalled"))
            { await Error(context, 503, "INSTALL_STATE_UNAVAILABLE"); return; }
            context.Response.Headers.ETag = $"\"v{revision}\"";
            await context.Response.WriteAsJsonAsync(new { id = installationId, phase, revision }, context.RequestAborted);
        }, TenantPermission.TeamManage, "INSTALL_STORE_UNAVAILABLE");
    }

    private static Task Error(HttpContext context, int status, string reason) =>
        OperationalErrors.WriteProblemAsync(context, status, reason, context.RequestAborted);

    private static async Task CreateAsync(HttpContext context, IConfiguration configuration, IInstallationAcceptanceStore store)
    {
        if (!TenantAuthorization.TryGetTenantId(context.Request.Headers, out var tenant))
        { await Error(context, 400, "TENANT_CONTEXT_INVALID"); return; }
        var scopes = context.User.FindAll("scope").ToArray();
        if (scopes.Length != 1 || !scopes[0].Value.Split(' ').Contains("integrations.install", StringComparer.Ordinal))
        { await Error(context, 403, "INSUFFICIENT_SCOPE"); return; }
        if (!context.Request.Headers.TryGetValue("Idempotency-Key", out var values) || values.Count != 1 ||
            !Guid.TryParseExact(values[0], "D", out var key) || !string.Equals(values[0], key.ToString("D"), StringComparison.Ordinal))
        { await Error(context, 400, "REQUEST_INVALID"); return; }
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var media) ||
            !string.Equals(media.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            media.Parameters.Any(p => !string.Equals(p.Name, "charset", StringComparison.OrdinalIgnoreCase)) ||
            media.Parameters.Count(p => string.Equals(p.Name, "charset", StringComparison.OrdinalIgnoreCase)) > 1 ||
            (media.CharSet is not null && !string.Equals(media.CharSet.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase)))
        { await Error(context, 415, "REQUEST_INVALID"); return; }
        const int maxBytes = 16384;
        if (context.Request.ContentLength > maxBytes) { await Error(context, 413, "REQUEST_INVALID"); return; }
        string canonical;
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[1024];
            int count;
            while ((count = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) != 0)
            {
                if (buffer.Length + count > maxBytes) { await Error(context, 413, "REQUEST_INVALID"); return; }
                buffer.Write(chunk, 0, count);
            }
            using var json = JsonDocument.Parse(buffer.ToArray());
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            string? manifestUrl = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in json.RootElement.EnumerateObject())
            {
                if (!seen.Add(property.Name) || property.Name != "manifestUrl" || property.Value.ValueKind != JsonValueKind.String)
                    throw new JsonException();
                manifestUrl = property.Value.GetString();
            }
            if (seen.Count != 1 || !ManifestUrlIdentity.TryCanonicalize(manifestUrl, out canonical)) throw new JsonException();
        }
        catch (JsonException) { await Error(context, 400, "REQUEST_INVALID"); return; }

        try
        {
            await using var connection = new NpgsqlConnection(DatabaseOptions.Parse(configuration.GetConnectionString("Platform")).ConnectionString);
            await connection.OpenAsync(context.RequestAborted);
            var issuer = context.User.FindFirst("iss")!.Value;
            var subject = context.User.FindFirst("sub")!.Value;
            if (!Guid.TryParseExact(context.TraceIdentifier, "N", out var correlation))
                throw new InvalidOperationException("INSTALL_CORRELATION_UNAVAILABLE");
            var receipt = await store.CreateAsync(connection, tenant, issuer, subject, key, canonical, correlation, context.RequestAborted);
            var location = $"/api/v1/integrations/installations/{receipt.InstallationId:D}";
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            context.Response.Headers.Location = location;
            await context.Response.WriteAsJsonAsync(new { installationId = receipt.InstallationId, status = "accepted", statusUrl = location, correlationId = receipt.CorrelationId }, context.RequestAborted);
        }
        catch (UnauthorizedAccessException) { await Error(context, 403, "TENANT_ACCESS_DENIED"); }
        catch (InvalidOperationException ex) when (ex.Message == "INSTALL_IDEMPOTENCY_CONFLICT") { await Error(context, 409, "INSTALL_IDEMPOTENCY_CONFLICT"); }
        catch (InvalidOperationException ex) when (ex.Message == "INSTALL_COMMIT_UNKNOWN") { await Error(context, 503, "INSTALL_COMMIT_UNKNOWN"); }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException)
        { await Error(context, 503, "INSTALL_STORE_UNAVAILABLE"); }
    }
}
