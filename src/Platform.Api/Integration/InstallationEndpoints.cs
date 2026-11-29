using System.Net.Http.Headers;
using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Platform.Api.Crm;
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
        endpoints.MapGet("/api/v1/integrations/installations", ListAsync)
            .RequireAuthorization().WithMetadata(new RequireInstallationAccessToken());
        endpoints.MapGet("/api/v1/integrations/installations/{id}", GetAsync)
            .RequireAuthorization().WithMetadata(new RequireInstallationAccessToken());
        endpoints.MapDelete("/api/v1/integrations/installations/{id}", UninstallAsync)
            .RequireAuthorization().WithMetadata(new RequireInstallationAccessToken());
        endpoints.MapPatch("/api/v1/integrations/installations/{id}", ChangeStateAsync)
            .RequireAuthorization().WithMetadata(new RequireInstallationAccessToken());
        endpoints.MapPost("/api/v1/integrations/installations/{id}/egress-consents", ConsentAsync)
            .RequireAuthorization().WithMetadata(new RequireInstallationAccessToken());
        endpoints.MapPost("/api/v1/integrations/installations/{id}/approvals", ApprovalAsync)
            .RequireAuthorization().WithMetadata(new RequireInstallationAccessToken());
        return endpoints;
    }

    private static async Task ChangeStateAsync(HttpContext context,IConfiguration configuration,string id)
    {
        var scopes=context.User.FindAll("scope").ToArray();
        if (scopes.Length!=1 || !scopes[0].Value.Split(' ').Contains("integrations.install",StringComparer.Ordinal))
        { await Error(context,403,"INSUFFICIENT_SCOPE"); return; }
        if (!Guid.TryParseExact(id,"D",out var installation)) { await Error(context,404,"NOT_FOUND"); return; }
        if (!context.Request.Headers.TryGetValue("If-Match",out var values) || values.Count==0) { await Error(context,428,"PRECONDITION_REQUIRED"); return; }
        if (values.Count!=1 || !InstallationDecisionInput.TryRevision(values[0],out var revision)) { await Error(context,400,"PRECONDITION_INVALID"); return; }
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType,out var media) ||
            !string.Equals(media.MediaType,"application/json",StringComparison.OrdinalIgnoreCase) ||
            media.Parameters.Any(p => !string.Equals(p.Name,"charset",StringComparison.OrdinalIgnoreCase)) ||
            media.Parameters.Count(p => string.Equals(p.Name,"charset",StringComparison.OrdinalIgnoreCase))>1 ||
            (media.CharSet is not null && !string.Equals(media.CharSet.Trim('"'),"utf-8",StringComparison.OrdinalIgnoreCase)))
        { await Error(context,415,"REQUEST_INVALID"); return; }
        const int limit=256;
        if (context.Request.ContentLength>limit) { await Error(context,413,"REQUEST_INVALID"); return; }
        string state;
        try
        {
            using var buffer=new MemoryStream(); var chunk=new byte[256]; int count;
            while ((count=await context.Request.Body.ReadAsync(chunk,context.RequestAborted))!=0)
            { if (buffer.Length+count>limit) { await Error(context,413,"REQUEST_INVALID"); return; } buffer.Write(chunk,0,count); }
            using var document=JsonDocument.Parse(buffer.ToArray(),new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=3 });
            var root=document.RootElement;
            if (root.ValueKind!=JsonValueKind.Object || root.GetPropertyCount()!=1 || !root.TryGetProperty("state",out var value) || value.ValueKind!=JsonValueKind.String ||
                value.GetString() is not ("active" or "disabled")) { await Error(context,400,"REQUEST_INVALID"); return; }
            state=value.GetString()!;
        }
        catch (JsonException) { await Error(context,400,"REQUEST_INVALID"); return; }
        if (state=="active") { await Error(context,409,"INSTALL_STATE_CONFLICT"); return; }
        var issuer=context.User.FindFirst("iss")!.Value; var subject=context.User.FindFirst("sub")!.Value; var completed=false;
        await TenantEndpointTransaction.RunAsync(context,configuration,true,async (connection,transaction,tenant,commit) =>
        {
            if (!Guid.TryParseExact(context.TraceIdentifier,"N",out var correlation)) throw new InvalidDataException();
            await using var command=new NpgsqlCommand("SELECT platform.begin_installation_disable(@tenant,@id,@issuer,@subject,@revision,@correlation)",connection,transaction);
            command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("id",installation); command.Parameters.AddWithValue("issuer",issuer);
            command.Parameters.AddWithValue("subject",subject); command.Parameters.AddWithValue("revision",revision); command.Parameters.AddWithValue("correlation",correlation);
            var outcome=(string?)await command.ExecuteScalarAsync(context.RequestAborted);
            if (outcome is not ("pending" or "revoking" or "completed"))
            {
                var (status,reason)=outcome switch { "not_found" => (404,"NOT_FOUND"),"stale" => (412,"PRECONDITION_FAILED"),"conflict" => (409,"INSTALL_STATE_CONFLICT"),_ => (503,"INSTALL_STORE_UNAVAILABLE") };
                await Error(context,status,reason); return;
            }
            try { await commit(); }
            catch (Exception error) when (error is NpgsqlException or TimeoutException) { await Error(context,503,"INSTALL_COMMIT_UNKNOWN"); return; }
            if (outcome=="completed") completed=true;
            else await Error(context,503,"INSTALL_DISABLE_PENDING");
        },TenantPermission.TeamManage,"INSTALL_STORE_UNAVAILABLE");
        if (completed) await GetAsync(context,configuration,id);
    }

    private static async Task UninstallAsync(HttpContext context,IConfiguration configuration,string id)
    {
        var scopes=context.User.FindAll("scope").ToArray();
        if (scopes.Length!=1 || !scopes[0].Value.Split(' ').Contains("integrations.install",StringComparer.Ordinal))
        { await Error(context,403,"INSUFFICIENT_SCOPE"); return; }
        if (!Guid.TryParseExact(id,"D",out var installation)) { await Error(context,404,"NOT_FOUND"); return; }
        if (!context.Request.Headers.TryGetValue("If-Match",out var values) || values.Count==0)
        { await Error(context,428,"PRECONDITION_REQUIRED"); return; }
        if (values.Count!=1 || !InstallationDecisionInput.TryRevision(values[0],out var revision))
        { await Error(context,400,"PRECONDITION_INVALID"); return; }
        var issuer=context.User.FindFirst("iss")!.Value; var subject=context.User.FindFirst("sub")!.Value;
        await TenantEndpointTransaction.RunAsync(context,configuration,true,async (connection,transaction,tenant,commit) =>
        {
            if (!Guid.TryParseExact(context.TraceIdentifier,"N",out var correlation)) throw new InvalidDataException();
            await using var command=new NpgsqlCommand("SELECT platform.uninstall_pending_installation(@tenant,@id,@issuer,@subject,@revision,@correlation)",connection,transaction);
            command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("id",installation);
            command.Parameters.AddWithValue("issuer",issuer); command.Parameters.AddWithValue("subject",subject);
            command.Parameters.AddWithValue("revision",revision); command.Parameters.AddWithValue("correlation",correlation);
            var outcome=(string?)await command.ExecuteScalarAsync(context.RequestAborted);
            if (outcome is "remediation" or "stale")
            {
                await using var request=new NpgsqlCommand("SELECT platform.request_installation_uninstall(@tenant,@id,@issuer,@subject,@revision,@correlation)",connection,transaction);
                request.Parameters.AddWithValue("tenant",tenant); request.Parameters.AddWithValue("id",installation);
                request.Parameters.AddWithValue("issuer",issuer); request.Parameters.AddWithValue("subject",subject);
                request.Parameters.AddWithValue("revision",revision); request.Parameters.AddWithValue("correlation",correlation);
                outcome=(string?)await request.ExecuteScalarAsync(context.RequestAborted);
            }
            if (outcome is not ("uninstalled" or "pending"))
            {
                var (status,reason)=outcome switch
                {
                    "not_found" => (404,"NOT_FOUND"), "stale" => (412,"PRECONDITION_FAILED"),
                    "forbidden" => (403,"TENANT_ACCESS_DENIED"), "remediation" => (409,"INSTALL_STATE_CONFLICT"),
                    _ => (503,"INSTALL_STORE_UNAVAILABLE")
                };
                await Error(context,status,reason); return;
            }
            try { await commit(); }
            catch (Exception error) when (error is NpgsqlException or TimeoutException)
            { await Error(context,503,"INSTALL_COMMIT_UNKNOWN"); return; }
            if (outcome=="pending") await Error(context,503,"INSTALL_DISABLE_PENDING");
            else context.Response.StatusCode=204;
        },TenantPermission.TeamManage,"INSTALL_STORE_UNAVAILABLE");
    }

    private static Task ConsentAsync(HttpContext context,IConfiguration configuration,string id) => DecisionAsync(context,configuration,id,false);
    private static Task ApprovalAsync(HttpContext context,IConfiguration configuration,string id) => DecisionAsync(context,configuration,id,true);

    private static async Task DecisionAsync(HttpContext context,IConfiguration configuration,string id,bool approval)
    {
        var scopes=context.User.FindAll("scope").ToArray();
        if (scopes.Length!=1 || !scopes[0].Value.Split(' ').Contains("integrations.install",StringComparer.Ordinal))
        { await Error(context,403,"INSUFFICIENT_SCOPE"); return; }
        if (!Guid.TryParseExact(id,"D",out var installation)) { await Error(context,404,"NOT_FOUND"); return; }
        if (!context.Request.Headers.TryGetValue("If-Match",out var values) || values.Count==0)
        { await Error(context,428,"PRECONDITION_REQUIRED"); return; }
        if (values.Count!=1 || !InstallationDecisionInput.TryRevision(values[0],out var revision))
        { await Error(context,400,"PRECONDITION_INVALID"); return; }
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType,out var media) ||
            !string.Equals(media.MediaType,"application/json",StringComparison.OrdinalIgnoreCase) ||
            media.Parameters.Any(p => !string.Equals(p.Name,"charset",StringComparison.OrdinalIgnoreCase)) ||
            media.Parameters.Count(p => string.Equals(p.Name,"charset",StringComparison.OrdinalIgnoreCase))>1 ||
            (media.CharSet is not null && !string.Equals(media.CharSet.Trim('"'),"utf-8",StringComparison.OrdinalIgnoreCase)))
        { await Error(context,415,"REQUEST_INVALID"); return; }
        const int maxBytes=16384;
        if (context.Request.ContentLength>maxBytes) { await Error(context,413,"REQUEST_INVALID"); return; }
        string manifestHash; string[] origins,schemas=[],grantedScopes=[];
        try
        {
            using var buffer=new MemoryStream(); var chunk=new byte[1024]; int count;
            while ((count=await context.Request.Body.ReadAsync(chunk,context.RequestAborted))!=0)
            {
                if (buffer.Length+count>maxBytes) { await Error(context,413,"REQUEST_INVALID"); return; }
                buffer.Write(chunk,0,count);
            }
            var body=new UTF8Encoding(false,true).GetString(buffer.ToArray());
            if (approval)
            {
                if (!InstallationDecisionInput.TryApproval(body,out var input)) { await Error(context,400,"REQUEST_INVALID"); return; }
                manifestHash=input!.ManifestHash; origins=input.Origins; schemas=input.SchemaHashes; grantedScopes=input.Scopes;
            }
            else
            {
                if (!InstallationDecisionInput.TryConsent(body,out var input)) { await Error(context,400,"REQUEST_INVALID"); return; }
                manifestHash=input!.ManifestHash; origins=input.Origins;
            }
        }
        catch (DecoderFallbackException) { await Error(context,400,"REQUEST_INVALID"); return; }
        var issuer=context.User.FindFirst("iss")!.Value; var subject=context.User.FindFirst("sub")!.Value;
        Guid request=default;
        await TenantEndpointTransaction.RunAsync(context,configuration,true,async (connection,transaction,tenant,commit) =>
        {
            await using (var durability=new NpgsqlCommand("SELECT current_setting('fsync')='on' AND current_setting('full_page_writes')='on'",connection,transaction))
                if (await durability.ExecuteScalarAsync(context.RequestAborted) is not true) throw new InvalidDataException();
            await using (var synchronous=new NpgsqlCommand("SET LOCAL synchronous_commit=on",connection,transaction))
                await synchronous.ExecuteNonQueryAsync(context.RequestAborted);
            await using (var current=new NpgsqlCommand("SELECT revision,phase FROM platform.installations WHERE tenant_id=@tenant AND id=@id",connection,transaction))
            {
                current.Parameters.AddWithValue("tenant",tenant); current.Parameters.AddWithValue("id",installation);
                await using var reader=await current.ExecuteReaderAsync(context.RequestAborted);
                if (!await reader.ReadAsync(context.RequestAborted)) { await Error(context,404,"NOT_FOUND"); return; }
                if (reader.GetInt64(0)!=revision) { await Error(context,412,"PRECONDITION_FAILED"); return; }
                if (reader.GetString(1)!=(approval ? "pending_approval" : "awaiting_egress_consent")) { await Error(context,409,"INSTALL_STATE_CONFLICT"); return; }
            }
            if (!Guid.TryParseExact(context.TraceIdentifier,"N",out var correlation)) throw new InvalidDataException();
            var enqueueSql=approval ? "SELECT platform.request_installation_approval(@id,@issuer,@subject,@revision,@hash,@schemas,@scopes,@origins,@correlation)" :
                "SELECT platform.request_installation_consent(@id,@issuer,@subject,@revision,@hash,@origins,@correlation)";
            await using (var enqueue=new NpgsqlCommand(enqueueSql,connection,transaction))
            {
                enqueue.Parameters.AddWithValue("id",installation); enqueue.Parameters.AddWithValue("issuer",issuer); enqueue.Parameters.AddWithValue("subject",subject);
                enqueue.Parameters.AddWithValue("revision",revision); enqueue.Parameters.AddWithValue("hash",manifestHash);
                enqueue.Parameters.AddWithValue("origins",origins); enqueue.Parameters.AddWithValue("correlation",correlation);
                if (approval) { enqueue.Parameters.AddWithValue("schemas",schemas); enqueue.Parameters.AddWithValue("scopes",grantedScopes); }
                if (await enqueue.ExecuteScalarAsync(context.RequestAborted) is not Guid accepted) { await Error(context,409,"INSTALL_STATE_CONFLICT"); return; }
                request=accepted;
            }
            try { await commit(); }
            catch (Exception error) when (error is NpgsqlException or TimeoutException)
            { await Error(context,503,"INSTALL_COMMIT_UNKNOWN"); request=default; }
        },TenantPermission.TeamManage,"INSTALL_STORE_UNAVAILABLE");
        if (request==Guid.Empty || context.Response.HasStarted) return;
        var started=Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started)<TimeSpan.FromSeconds(10))
        {
            string? state=null,result=null; bool found=false;
            await TenantEndpointTransaction.RunAsync(context,configuration,false,async (connection,transaction,_,commit) =>
            {
                var statusSql=approval ? "SELECT state,result FROM platform.get_installation_approval_request(@id,@issuer,@subject)" :
                    "SELECT state,result FROM platform.get_installation_consent_request(@id,@issuer,@subject)";
                await using var status=new NpgsqlCommand(statusSql,connection,transaction);
                status.Parameters.AddWithValue("id",request); status.Parameters.AddWithValue("issuer",issuer); status.Parameters.AddWithValue("subject",subject);
                await using (var reader=await status.ExecuteReaderAsync(context.RequestAborted))
                    if (await reader.ReadAsync(context.RequestAborted)) { found=true; state=reader.GetString(0); result=reader.IsDBNull(1) ? null : reader.GetString(1); }
                await commit();
            },TenantPermission.TeamManage,"INSTALL_STORE_UNAVAILABLE");
            if (context.Response.HasStarted) return;
            if (!found) { await Error(context,404,"NOT_FOUND"); return; }
            if (state=="completed" && result=="accepted")
            { context.Response.StatusCode=approval ? 200 : 202; await GetAsync(context,configuration,id); return; }
            if (state=="failed")
            {
                var (status,reason)=result switch
                {
                    "forbidden" => (403,"TENANT_ACCESS_DENIED"), "not_found" => (404,"NOT_FOUND"),
                    "stale" => (412,"PRECONDITION_FAILED"), _ => (409,"INSTALL_STATE_CONFLICT")
                };
                await Error(context,status,reason); return;
            }
            if (state!="pending") { await Error(context,503,"INSTALL_STORE_UNAVAILABLE"); return; }
            await Task.Delay(200,context.RequestAborted);
        }
        await Error(context,503,"INSTALL_COMMIT_UNKNOWN");
    }

    private static async Task ListAsync(HttpContext context,IConfiguration configuration)
    {
        var scopes=context.User.FindAll("scope").ToArray();
        if (scopes.Length!=1 || !scopes[0].Value.Split(' ').Contains("integrations.install",StringComparer.Ordinal))
        { await Error(context,403,"INSUFFICIENT_SCOPE"); return; }
        if (context.Request.Query.Keys.Any(key => key is not ("limit" or "cursor")))
        { await Error(context,400,"REQUEST_INVALID"); return; }
        var limit=20;
        if (context.Request.Query.TryGetValue("limit",out var limits) &&
            (limits.Count!=1 || !int.TryParse(limits[0],NumberStyles.None,CultureInfo.InvariantCulture,out limit) || limit is <1 or >100))
        { await Error(context,400,"REQUEST_INVALID"); return; }
        if (context.Request.Query.TryGetValue("cursor",out var cursors) && (cursors.Count!=1 || cursors[0] is not { Length: >0 and <=2048 }))
        { await Error(context,400,"CURSOR_INVALID"); return; }
        await TenantEndpointTransaction.RunAsync(context,configuration,false,async (connection,transaction,tenant,commit) =>
        {
            if (!CrmCollectionCursor.TryCreate(configuration,out var signer)) { await Error(context,503,"CRM_CURSOR_UNAVAILABLE"); return; }
            Guid? after=null;
            if (context.Request.Query.TryGetValue("cursor",out var values))
            {
                if (!signer!.TryDecode(values[0]!,tenant,"installations",null,out var anchor)) { await Error(context,400,"CURSOR_INVALID"); return; }
                after=anchor;
            }
            var rows=new List<(Guid Id,Dictionary<string,object?> Body)>();
            await using (var command=new NpgsqlCommand("""
                SELECT i.id,i.phase,i.revision,i.failure_reason,i.failure_retryable,i.correlation_id,
                  s.module_id,s.version,s.manifest_hash,s.requested_scopes,s.requested_origins,s.schema_origins,t.schemas::text,i.last_health_at,g.granted_scopes,
                  CASE WHEN i.phase='disabled' THEN platform.installation_disable_pending(@tenant,i.id) ELSE false END
                FROM platform.installations i
                LEFT JOIN LATERAL platform.get_installation_manifest_summary(@tenant,i.id) s ON true
                LEFT JOIN LATERAL platform.get_installation_schema_summary(@tenant,i.id) t ON true
                LEFT JOIN LATERAL platform.get_installation_granted_scopes(@tenant,i.id) g ON true
                WHERE i.tenant_id=@tenant AND (@after IS NULL OR i.id>@after)
                ORDER BY i.id LIMIT @limit
                """,connection,transaction))
            {
                command.Parameters.AddWithValue("tenant",tenant);
                command.Parameters.AddWithValue("after",NpgsqlDbType.Uuid,(object?)after ?? DBNull.Value);
                command.Parameters.AddWithValue("limit",limit+1);
                await using var reader=await command.ExecuteReaderAsync(context.RequestAborted);
                while (await reader.ReadAsync(context.RequestAborted))
                {
                    var id=reader.GetGuid(0); var phase=reader.GetString(1); var revision=reader.GetInt64(2);
                    if (reader.GetBoolean(15)) { await Error(context,503,"INSTALL_DISABLE_PENDING"); return; }
                    var item=new Dictionary<string,object?> { ["id"]=id,["phase"]=phase,["revision"]=revision };
                    if (!reader.IsDBNull(6))
                    {
                        item["moduleId"]=reader.GetString(6); item["version"]=reader.GetString(7); item["manifestHash"]=reader.GetString(8);
                        item["requestedScopes"]=reader.GetFieldValue<string[]>(9); item["requestedOrigins"]=reader.GetFieldValue<string[]>(10);
                        item["requestedSchemaOrigins"]=reader.GetFieldValue<string[]>(11); item["lastHealthAt"]=reader.IsDBNull(13) ? null : reader.GetDateTime(13);
                        if (phase is "pending_approval" or "activating" or "active" or "degraded" or "disabled")
                        {
                            if (reader.IsDBNull(12) || (phase is "active" or "degraded" && (reader.IsDBNull(13) || reader.IsDBNull(14)))) { await Error(context,503,"INSTALL_STATE_UNAVAILABLE"); return; }
                            item["schemas"]=JsonSerializer.Deserialize<JsonElement>(reader.GetString(12));
                            if (phase is "active" or "degraded") item["grantedScopes"]=reader.GetFieldValue<string[]>(14);
                        }
                        else if (phase=="uninstalled")
                        {
                            item["schemasVerified"]=!reader.IsDBNull(12);
                            if (!reader.IsDBNull(12)) item["schemas"]=JsonSerializer.Deserialize<JsonElement>(reader.GetString(12));
                        }
                        else if (phase is not ("awaiting_egress_consent" or "fetching_schemas" or "failed"))
                        { await Error(context,503,"INSTALL_STATE_UNAVAILABLE"); return; }
                    }
                    else if (phase is not ("pending_manifest" or "uninstalled" or "failed"))
                    { await Error(context,503,"INSTALL_STATE_UNAVAILABLE"); return; }
                    if (phase=="failed")
                    {
                        if (reader.IsDBNull(3) || reader.IsDBNull(4)) { await Error(context,503,"INSTALL_STATE_UNAVAILABLE"); return; }
                        item["reason"]=reader.GetString(3); item["retryable"]=reader.GetBoolean(4); item["correlationId"]=reader.GetGuid(5);
                    }
                    rows.Add((id,item));
                }
            }
            string? next=null;
            if (rows.Count>limit) { rows.RemoveAt(rows.Count-1); next=signer!.Encode(tenant,"installations",null,rows[^1].Id); }
            await commit();
            await context.Response.WriteAsJsonAsync(new { items=rows.Select(row => row.Body),nextCursor=next },context.RequestAborted);
        },TenantPermission.TeamManage,"INSTALL_STORE_UNAVAILABLE");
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
                  s.module_id,s.version,s.manifest_hash,s.requested_scopes,s.requested_origins,s.schema_origins,t.schemas::text,i.last_health_at,g.granted_scopes,
                  CASE WHEN i.phase='disabled' THEN platform.installation_disable_pending(@tenant,i.id) ELSE false END
                FROM platform.installations i
                LEFT JOIN LATERAL platform.get_installation_manifest_summary(@tenant,@id) s ON true
                LEFT JOIN LATERAL platform.get_installation_schema_summary(@tenant,@id) t ON true
                LEFT JOIN LATERAL platform.get_installation_granted_scopes(@tenant,@id) g ON true
                WHERE i.tenant_id=@tenant AND i.id=@id
                """, connection, transaction);
            command.Parameters.AddWithValue("tenant", tenant);
            command.Parameters.AddWithValue("id", installationId);
            await using var reader = await command.ExecuteReaderAsync(context.RequestAborted);
            if (!await reader.ReadAsync(context.RequestAborted))
            { await Error(context, 404, "NOT_FOUND"); return; }
            var phase = reader.GetString(0);
            var revision = reader.GetInt64(1);
            if (reader.GetBoolean(14)) { await Error(context,503,"INSTALL_DISABLE_PENDING"); return; }
            if (phase is "pending_approval" or "activating" or "active" or "degraded" or "disabled" && !reader.IsDBNull(5) && !reader.IsDBNull(11))
            {
                if (phase is "active" or "degraded" && (reader.IsDBNull(12) || reader.IsDBNull(13))) { await Error(context,503,"INSTALL_STATE_UNAVAILABLE"); return; }
                var moduleId=reader.GetString(5);
                var version=reader.GetString(6);
                var manifestHash=reader.GetString(7);
                var requestedScopes=reader.GetFieldValue<string[]>(8);
                var requestedOrigins=reader.GetFieldValue<string[]>(9);
                var requestedSchemaOrigins=reader.GetFieldValue<string[]>(10);
                var schemas=JsonSerializer.Deserialize<JsonElement>(reader.GetString(11));
                context.Response.Headers.ETag=$"\"v{revision}\"";
                DateTime? lastHealthAt=reader.IsDBNull(12) ? null : reader.GetDateTime(12);
                if (phase is "active" or "degraded")
                    await context.Response.WriteAsJsonAsync(new { id=installationId,phase,revision,moduleId,version,manifestHash,requestedScopes,requestedSchemaOrigins,requestedOrigins,schemas,lastHealthAt,grantedScopes=reader.GetFieldValue<string[]>(13) },context.RequestAborted);
                else await context.Response.WriteAsJsonAsync(new { id=installationId,phase,revision,moduleId,version,manifestHash,requestedScopes,requestedSchemaOrigins,requestedOrigins,schemas,lastHealthAt },context.RequestAborted);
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
