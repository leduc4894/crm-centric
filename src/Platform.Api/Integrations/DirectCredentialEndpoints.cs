using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using Platform.Api.Identity;
using Platform.Api.Operations;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;

namespace Platform.Api.Integrations;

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
        routes.MapGet("/credentials", ExecuteAsync);
        routes.MapPut("/credentials/{slot}", ExecuteAsync);
        routes.MapDelete("/credentials/{slot}", ExecuteAsync);
        routes.MapPost("/credentials/{slot}/test", UnavailableAsync);
        routes.MapGet("/credential-operations/{operationId}", ExecuteAsync);
    }

    private static Task UnavailableAsync(HttpContext context, IConfiguration configuration, string id) =>
        RunAsync(context, configuration, id, true);
    private static Task ExecuteAsync(HttpContext context, IConfiguration configuration, string id) =>
        RunAsync(context, configuration, id, false);

    private static async Task RunAsync(HttpContext context, IConfiguration configuration, string id, bool unavailable)
    {
        // Even the authorization and metadata reads for an enabled operation run under the
        // same lease as its provider I/O. Without a grant, authorization still runs so the
        // fail-closed response does not reveal cross-tenant connection existence.
        var host = context.RequestServices.GetServices<IHostedService>().OfType<DirectCredentialWorkerHost>().SingleOrDefault();
        using var access = host?.TryAcquireCredentialAccess();
        IConfiguration databaseConfiguration = access is null ? configuration : new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string,string?> { ["ConnectionStrings:Platform"]=access.ConnectionString }).Build();
        await TenantEndpointTransaction.RunAsync(context, databaseConfiguration, false, async (db, tx, tenant, commit) =>
        {
            if (!Guid.TryParseExact(id, "D", out var connectionId) ||
                (context.Request.RouteValues.TryGetValue("slot", out var slotValue) &&
                 slotValue?.ToString() is not ("outbound-api-key" or "inbound-hmac")) ||
                (context.Request.RouteValues.TryGetValue("operationId", out var operationValue) &&
                 !Guid.TryParseExact(operationValue?.ToString(), "D", out _)))
            { await Error(context, 400, "REQUEST_INVALID"); return; }
            if (access is not null)
            {
                await using var roleCheck = new NpgsqlCommand("""
                    SELECT current_user=session_user AND NOT r.rolsuper AND NOT r.rolbypassrls AND NOT r.rolcreaterole
                      AND NOT has_function_privilege(current_user,'platform.publish_direct_credential(uuid,uuid,uuid,text,text,uuid,text)','EXECUTE')
                      AND NOT has_function_privilege(current_user,'platform.claim_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid)','EXECUTE')
                      AND (SELECT count(*)=3 AND NOT bool_or(has_table_privilege(current_user,c.oid,'INSERT,UPDATE,DELETE,TRUNCATE')
                                                           OR has_any_column_privilege(current_user,c.oid,'INSERT,UPDATE,REFERENCES'))
                           FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
                           WHERE n.nspname='integration' AND c.relname IN ('direct_credential_bindings','direct_credential_operations','direct_credential_test_limits'))
                    FROM pg_catalog.pg_roles r WHERE r.rolname=current_user
                    """, db, tx);
                if (await roleCheck.ExecuteScalarAsync(context.RequestAborted) is not true)
                { await Error(context, 503, "DIRECT_WORKER_ROLE_INVALID"); return; }
            }
            var issuer = context.User.FindFirst("iss")!.Value;
            var subject = context.User.FindFirst("sub")!.Value;
            var connection = await DirectConnectionStore.ReadAsync(db, tx, tenant, connectionId, issuer, subject, context.RequestAborted);
            if (connection is null) { await Error(context, 404, "NOT_FOUND"); return; }
            if (access is null) { await commit(); await Error(context, 503, "DIRECT_RESTORE_FENCE_REQUIRED"); return; }
            if (unavailable)
            {
                var testSlot=context.Request.RouteValues["slot"]!.ToString()!;
                if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
                { await Error(context,400,"REQUEST_INVALID"); return; }
                var testPrecondition=MembershipPreconditions.Parse(context.Request.Headers.IfMatch,out var expectedVersion);
                if (testPrecondition!=MembershipPreconditionResult.Valid)
                { await Error(context,testPrecondition==MembershipPreconditionResult.Missing?428:400,testPrecondition==MembershipPreconditionResult.Missing?"PRECONDITION_REQUIRED":"PRECONDITION_INVALID"); return; }
                if (expectedVersion!=connection.Version) { await Error(context,412,"VERSION_CONFLICT"); return; }
                await using var rate=new NpgsqlCommand("SELECT platform.admit_direct_credential_test($1,$2,$3,$4)",db,tx);
                foreach(object value in new object[]{tenant,connectionId,issuer,subject}) rate.Parameters.Add(new NpgsqlParameter{Value=value});
                var admitted=await rate.ExecuteScalarAsync(context.RequestAborted) is true;
                await commit();
                if (!admitted) { await Error(context,429,"DIRECT_CREDENTIAL_TEST_RATE_LIMITED"); return; }
                if (testSlot=="outbound-api-key" && access.Profiles.Resolve(connection.BaseUrl) is null)
                {
                    await context.Response.WriteAsJsonAsync(new { status="unavailable",reasonToken="DIRECT_CREDENTIAL_TEST_UNAVAILABLE",correlationId=Guid.NewGuid() },context.RequestAborted);
                    return;
                }
                var result=testSlot=="inbound-hmac"
                    ? await access.Provisioner.TestInboundAsync(issuer,subject,tenant,connectionId,expectedVersion,context.RequestAborted)
                    : await access.Provisioner.TestOutboundAsync(issuer,subject,tenant,connectionId,expectedVersion,connection.BaseUrl,
                        access.Profiles,access.Transport,access.ConnectionString,context.RequestAborted);
                if (result.Reason=="DIRECT_CREDENTIAL_FORBIDDEN") { await Error(context,403,result.Reason); return; }
                await context.Response.WriteAsJsonAsync(new { status=result.State,reasonToken=result.Reason,correlationId=result.CorrelationId },context.RequestAborted);
                return;
            }
            if (HttpMethods.IsGet(context.Request.Method))
            {
                if (context.Request.RouteValues.TryGetValue("operationId", out var operation))
                {
                    var result = await DirectCredentialStore.PollDetailsAsync(db, tx, tenant, connectionId, Guid.Parse(operation!.ToString()!), issuer, subject, context.RequestAborted);
                    await commit();
                    if (result.OperationId is null) { await Error(context, 404, "NOT_FOUND"); return; }
                    if (result.Status is "retry_required" or "failed" && (result.Reason is null || result.Correlation is null))
                    { await Error(context, 503, "DIRECT_CREDENTIAL_STATUS_UNAVAILABLE"); return; }
                    await WriteOperation(context, result.OperationId.Value, result.Status, result.Reason ?? "OK", result.Correlation ?? Guid.Empty);
                }
                else
                {
                    var slots = await DirectCredentialStore.ListAsync(db, tx, tenant, connectionId, issuer, subject, context.RequestAborted);
                    await commit();
                    context.Response.Headers.ETag = MembershipPreconditions.Format(connection.Version);
                    await context.Response.WriteAsJsonAsync(new { items = slots.Select(s => new { slot=s.Slot, version=s.Version, status=s.Status, keyId=s.PublicKeyId }) }, context.RequestAborted);
                }
                return;
            }
            var precondition = MembershipPreconditions.Parse(context.Request.Headers.IfMatch, out var version);
            if (precondition != MembershipPreconditionResult.Valid)
            { await Error(context, precondition == MembershipPreconditionResult.Missing ? 428 : 400, precondition == MembershipPreconditionResult.Missing ? "PRECONDITION_REQUIRED" : "PRECONDITION_INVALID"); return; }
            var keyValues = context.Request.Headers["Idempotency-Key"];
            if (keyValues.Count != 1 || !Guid.TryParseExact(keyValues[0], "D", out var key) || key == Guid.Empty || key.ToString("D") != keyValues[0])
            { await Error(context, 400, "REQUEST_INVALID"); return; }
            await commit();
            var slot = context.Request.RouteValues["slot"]!.ToString()!;
            DirectProvisionResult resultWrite;
            if (HttpMethods.IsDelete(context.Request.Method))
                resultWrite = await access.Revocation.RevokeAsync(issuer, subject, tenant, connectionId, slot, key, version, context.RequestAborted);
            else
            {
                if (!context.Request.HasJsonContentType()) { await Error(context, 415, "REQUEST_INVALID"); return; }
                var body = new byte[32769]; byte[]? material = null;
                try
                {
                    var length = 0;
                    while (length < body.Length)
                    {
                        var count = await context.Request.Body.ReadAsync(body.AsMemory(length), context.RequestAborted);
                        if (count == 0) break;
                        length += count;
                    }
                    if (length == body.Length) { await Error(context, 413, "REQUEST_INVALID"); return; }
                    material = Parse(body.AsSpan(0, length), slot);
                    if (material is null) { await Error(context, 400, "REQUEST_INVALID"); return; }
                    resultWrite = await access.Provisioner.SaveAsync(issuer, subject, tenant, connectionId, slot, key, version, material, context.RequestAborted);
                }
                finally { CryptographicOperations.ZeroMemory(body); if (material is not null) CryptographicOperations.ZeroMemory(material); }
            }
            if (resultWrite.OperationId is null || resultWrite.State is not ("published" or "revoked"))
            {
                var status = resultWrite.State switch { "not_found" => 404, "stale" => 412, "conflict" or "busy" => 409, "failed" when resultWrite.Reason == "DIRECT_CREDENTIAL_FORBIDDEN" => 403, _ => 503 };
                await Error(context, status, resultWrite.Reason); return;
            }
            context.Response.StatusCode = 202;
            await WriteOperation(context, resultWrite.OperationId.Value, resultWrite.State, resultWrite.Reason, resultWrite.CorrelationId);
        }, TenantPermission.IntegrationsInstall, "DIRECT_CONNECTION_UNAVAILABLE",
            HttpMethods.IsGet(context.Request.Method) && !context.Request.RouteValues.ContainsKey("operationId")
                ? System.Data.IsolationLevel.RepeatableRead : System.Data.IsolationLevel.ReadCommitted);
    }

    private static async Task WriteOperation(HttpContext context, Guid id, string state, string reason, Guid correlation)
    {
        var status = state switch { "published" => "active", "reserved" => "pending", _ => state };
        if (status is "retry_required" or "failed")
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Platform.DirectCredentials")
                .LogWarning("Direct credential status {Reason} {CorrelationId}", reason, correlation);
            await context.Response.WriteAsJsonAsync(new { id, status, reasonToken=reason, correlationId=correlation }, context.RequestAborted);
        }
        else await context.Response.WriteAsJsonAsync(new { id, status }, context.RequestAborted);
    }
    private static Task Error(HttpContext context, int status, string reason) => OperationalErrors.WriteProblemAsync(context,status,reason,context.RequestAborted);

    private static byte[]? Parse(ReadOnlySpan<byte> body, string slot)
    {
        byte[] scratch = new byte[24576];
        try
        {
            var reader = new Utf8JsonReader(body);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            bool hasSlot=false, hasValue=false; int length=0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) return null;
                var slotProperty = reader.ValueTextEquals("slot"u8);
                var valueProperty = reader.ValueTextEquals("value"u8);
                if ((!slotProperty && !valueProperty) || (slotProperty && hasSlot) || (valueProperty && hasValue) || !reader.Read() || reader.TokenType != JsonTokenType.String) return null;
                if (slotProperty) { hasSlot=true; if (!reader.ValueTextEquals(slot)) return null; }
                else { hasValue=true; length=reader.CopyString(scratch); }
            }
            if (!hasSlot || !hasValue || reader.TokenType != JsonTokenType.EndObject || reader.Read()) return null;
            if (slot == "outbound-api-key")
            {
                if (length is < 1 or > 4096) return null;
                for (var i=0;i<length;i++) if (scratch[i] is < 0x20 or > 0x7e) return null;
                return scratch.AsSpan(0,length).ToArray();
            }
            if (length != 44) return null;
            var result = new byte[32];
            if (Base64.DecodeFromUtf8(scratch.AsSpan(0,length), result, out var consumed, out var written) != OperationStatus.Done || consumed != length || written != 32)
            { CryptographicOperations.ZeroMemory(result); return null; }
            Span<byte> canonical = stackalloc byte[44];
            Base64.EncodeToUtf8(result,canonical,out _,out _);
            if (!canonical.SequenceEqual(scratch.AsSpan(0,length))) { CryptographicOperations.ZeroMemory(result); return null; }
            return result;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { return null; }
        finally { CryptographicOperations.ZeroMemory(scratch); }
    }
}
