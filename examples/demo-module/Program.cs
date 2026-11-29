using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

var builder=WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
byte[] key;
byte[]? loadedKey=null;
string module,hash;
Guid installation;
try
{
    module=builder.Configuration["DemoModule:ModuleId"] ?? "";
    hash=builder.Configuration["DemoModule:ManifestHash"] ?? "";
    var rawId=builder.Configuration["DemoModule:InstallationId"] ?? "";
    var path=builder.Configuration["DemoModule:ChallengeKeyFile"] ?? "";
    if (module.Length is <3 or >128 || !Regex.IsMatch(module,"\\A[a-z0-9]+(?:\\.[a-z0-9-]+)+\\z",RegexOptions.CultureInvariant) ||
        hash.Length!=64 || hash.Any(c => c is not (>= 'a' and <= 'f' or >= '0' and <= '9')) ||
        !Guid.TryParseExact(rawId,"D",out installation) || installation==Guid.Empty || installation.ToString("D")!=rawId ||
        !Path.IsPathFullyQualified(path) || new FileInfo(path).Length!=32) throw new ArgumentException();
    if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
    var mode=File.GetUnixFileMode(path);
    if ((mode & (UnixFileMode.GroupRead|UnixFileMode.GroupWrite|UnixFileMode.GroupExecute|UnixFileMode.OtherRead|UnixFileMode.OtherWrite|UnixFileMode.OtherExecute))!=0) throw new ArgumentException();
    loadedKey=new byte[32];
    using (var stream=File.OpenRead(path)) { stream.ReadExactly(loadedKey); if (stream.ReadByte()!=-1) throw new ArgumentException(); }
    key=loadedKey; loadedKey=null;
}
catch
{
    if (loadedKey is not null) CryptographicOperations.ZeroMemory(loadedKey);
    await Console.Error.WriteLineAsync(JsonSerializer.Serialize(new { reasonToken="DEMO_CONFIGURATION_INVALID",correlationId=Guid.NewGuid().ToString("N") }));
    return 1;
}
var app=builder.Build();
ReceiverTokenProfile? tokenProfile=null;
ReceiverGateClient? gateClient=null;
ReceiverActionStore? actionStore=null;
try
{
    tokenProfile=ReceiverTokenProfile.Load(builder.Configuration,app.Environment);
    gateClient=ReceiverGateClient.Load(builder.Configuration,app.Environment);
    actionStore=ReceiverActionStore.Load(builder.Configuration,app.Environment,installation);
    if ((gateClient is not null && tokenProfile is null) || (actionStore is not null && gateClient is null)) throw new ArgumentException();
}
catch
{
    tokenProfile?.Dispose(); gateClient?.Dispose(); if (actionStore is not null) await actionStore.DisposeAsync();
    CryptographicOperations.ZeroMemory(key);
    await Console.Error.WriteLineAsync(JsonSerializer.Serialize(new { reasonToken="DEMO_CONFIGURATION_INVALID",correlationId=Guid.NewGuid().ToString("N") }));
    await app.DisposeAsync(); return 1;
}
app.Lifetime.ApplicationStopped.Register(() => CryptographicOperations.ZeroMemory(key));
if (gateClient is not null) app.Lifetime.ApplicationStopped.Register(gateClient.Dispose);
if (tokenProfile is not null) app.Lifetime.ApplicationStopped.Register(tokenProfile.Dispose);
app.Use(async (context,next) => {
    context.Response.Headers.CacheControl="no-store";
    var localTest=app.Environment.IsEnvironment("Testing") && context.Connection.RemoteIpAddress is { } peer && IPAddress.IsLoopback(peer);
    if (!context.Request.IsHttps && !localTest) { await Problem(context,400,"HTTPS_REQUIRED"); return; }
    try { await next(); }
    catch (Exception) { if (context.Response.HasStarted) context.Abort(); else await Problem(context,503,"DEMO_UNAVAILABLE"); }
});
app.MapGet("/health",() => Results.Json(new { status="ok" }));
app.MapPost("/api/v1/actions/echo",async (HttpContext context) => {
    if (tokenProfile is null) { await Problem(context,503,"INTEGRATION_AUTH_UNAVAILABLE"); return; }
    var headers=context.Request.Headers.Authorization;
    if (headers.Count!=1 || !AuthenticationHeaderValue.TryParse(headers[0],out var authentication) ||
        !string.Equals(authentication.Scheme,"Bearer",StringComparison.OrdinalIgnoreCase) || authentication.Parameter is not { Length:>0 } token)
    { await Problem(context,401,"AUTHENTICATION_REQUIRED"); return; }
    var tokenEvidence=await tokenProfile.ValidateAsync(token,context.RequestAborted);
    if (tokenEvidence is null) { await Problem(context,401,"AUTHENTICATION_REQUIRED"); return; }
    if (gateClient is null) { await Problem(context,503,"INTEGRATION_AUTH_UNAVAILABLE"); return; }
    var fixture=app.Environment.IsEnvironment("Testing") && context.Connection.RemoteIpAddress is { } peer && IPAddress.IsLoopback(peer);
    if (!gateClient.MatchesActionEndpoint(context.Request,fixture)) { await Problem(context,400,"DEMO_ACTION_INVALID"); return; }
    var contentType=context.Request.Headers.ContentType;
    if (contentType.Count!=1 || !MediaTypeHeaderValue.TryParse(contentType[0],out var media) ||
        !string.Equals(media.MediaType,"application/json",StringComparison.OrdinalIgnoreCase) || media.Parameters.Count>1 ||
        media.Parameters.Any(p => !string.Equals(p.Name,"charset",StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(p.Value?.Trim('"'),"utf-8",StringComparison.OrdinalIgnoreCase)))
    { await Problem(context,415,"DEMO_CONTENT_TYPE_INVALID"); return; }
    if (context.Request.ContentLength>262144) { await Problem(context,413,"DEMO_REQUEST_TOO_LARGE"); return; }
    using var bytes=new MemoryStream(); var chunk=new byte[4096];
    try
    {
        int count;
        while ((count=await context.Request.Body.ReadAsync(chunk,context.RequestAborted))!=0)
        {
            if (bytes.Length+count>262144) { await Problem(context,413,"DEMO_REQUEST_TOO_LARGE"); return; }
            bytes.Write(chunk,0,count);
        }
        var idempotency=context.Request.Headers["Idempotency-Key"];
        if (idempotency.Count!=1 || !bytes.TryGetBuffer(out var data) ||
            !ReceiverActionInput.TryParse(data.AsMemory(0,(int)bytes.Length),idempotency[0],out var run,out var externalId,out var message))
        { await Problem(context,400,"DEMO_ACTION_INVALID"); return; }
        var hash=Convert.ToHexStringLower(SHA256.HashData(data.AsSpan(0,(int)bytes.Length)));
        var decision=await gateClient.CheckAsync(run,hash,token,context.RequestAborted);
        if (decision.Result==ReceiverGateResult.Deny) { await Problem(context,403,"INTEGRATION_AUTH_DENIED"); return; }
        if (decision.Result!=ReceiverGateResult.Allow || decision.Evidence is null || actionStore is null)
        { decision.Evidence?.Close(); await Problem(context,503,"INTEGRATION_AUTH_UNAVAILABLE"); return; }
        try
        {
            var effect=await actionStore.ApplyAsync(run,hash,externalId,message,tokenEvidence,decision.Evidence,context.RequestAborted);
            if (!decision.Evidence.IsFreshForCommit || !tokenEvidence.IsFresh || !decision.Evidence.IsFreshForCommit)
            { await Problem(context,503,"INTEGRATION_AUTH_UNAVAILABLE"); return; }
            if (effect.Outcome==ReceiverEffectOutcome.NotFound) { await Problem(context,404,"DEMO_CONTACT_NOT_FOUND"); return; }
            if (effect.Outcome==ReceiverEffectOutcome.Conflict) { await Problem(context,409,"ACTION_ID_CONFLICT"); return; }
            if (effect.Outcome!=ReceiverEffectOutcome.Success) { await Problem(context,503,"DEMO_STORE_UNAVAILABLE"); return; }
            await context.Response.WriteAsJsonAsync(new { actionRunId=run.ToString("D"),output=new { message=effect.Message } });
        }
        finally { decision.Evidence.Close(); }
    }
    finally { CryptographicOperations.ZeroMemory(chunk); if (bytes.TryGetBuffer(out var held)) CryptographicOperations.ZeroMemory(held.AsSpan()); }
});
app.MapPost("/.well-known/crm-installation-challenge",async (HttpContext context) => {
    var contentType=context.Request.Headers.ContentType;
    if (contentType.Count!=1 || !MediaTypeHeaderValue.TryParse(contentType[0],out var media) ||
        !string.Equals(media.MediaType,"application/json",StringComparison.OrdinalIgnoreCase) || media.Parameters.Count>1 ||
        media.Parameters.Any(p => !string.Equals(p.Name,"charset",StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(p.Value?.Trim('"'),"utf-8",StringComparison.OrdinalIgnoreCase)))
    { await Problem(context,415,"DEMO_CONTENT_TYPE_INVALID"); return; }
    if (context.Request.ContentLength>4096) { await Problem(context,413,"DEMO_REQUEST_TOO_LARGE"); return; }
    using var bytes=new MemoryStream(); var chunk=new byte[1024];
    try
    {
        int count;
        while ((count=await context.Request.Body.ReadAsync(chunk,context.RequestAborted))!=0)
        {
            if (bytes.Length+count>4096) { await Problem(context,413,"DEMO_REQUEST_TOO_LARGE"); return; }
            bytes.Write(chunk,0,count);
        }
        if (!bytes.TryGetBuffer(out var data)) { await Problem(context,400,"DEMO_CHALLENGE_INVALID"); return; }
        using var json=JsonDocument.Parse(data.AsMemory(0,(int)bytes.Length),new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=4 });
        var root=json.RootElement;
        string[] fields=["challengeId","installationId","manifestHash","source","nonce","expiresAt"];
        if (root.ValueKind!=JsonValueKind.Object || root.GetPropertyCount()!=fields.Length || root.EnumerateObject().Any(p => !fields.Contains(p.Name,StringComparer.Ordinal))) throw new InvalidDataException();
        var rawChallenge=root.GetProperty("challengeId").GetString(); var rawInstallation=root.GetProperty("installationId").GetString();
        var rawHash=root.GetProperty("manifestHash").GetString(); var source=root.GetProperty("source").GetString(); var nonce=root.GetProperty("nonce").GetString();
        if (!Guid.TryParseExact(rawChallenge,"D",out var challenge) || challenge==Guid.Empty || rawChallenge!=challenge.ToString("D") ||
            rawInstallation!=installation.ToString("D") || rawHash!=hash || source!=$"/modules/{module}/installations/{installation:D}" ||
            nonce is not { Length:43 } || !Base64Url.IsValid(nonce) || !Base64Url.TryDecodeFromChars(nonce,new byte[32],out var written) || written!=32 ||
            !root.GetProperty("expiresAt").TryGetInt64(out var expires) || expires<=DateTimeOffset.UtcNow.ToUnixTimeSeconds() || expires>DateTimeOffset.UtcNow.ToUnixTimeSeconds()+120)
            throw new InvalidDataException();
        var nonceBytes=Base64Url.DecodeFromChars(nonce);
        try { if (Base64Url.EncodeToString(nonceBytes)!=nonce) throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(nonceBytes); }
        var frame=$"crm-install-challenge-v1\nPOST\n/.well-known/crm-installation-challenge\n{rawChallenge}\n{rawInstallation}\n{rawHash}\n{source}\n{nonce}\n{expires.ToString(CultureInfo.InvariantCulture)}\n";
        var mac=HMACSHA256.HashData(key,Encoding.ASCII.GetBytes(frame));
        try { await context.Response.WriteAsJsonAsync(new { challengeId=rawChallenge,installationId=rawInstallation,manifestHash=rawHash,source,nonce,expiresAt=expires,signature=Base64Url.EncodeToString(mac) }); }
        finally { CryptographicOperations.ZeroMemory(mac); }
    }
    catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException)
    { await Problem(context,400,"DEMO_CHALLENGE_INVALID"); }
    finally { CryptographicOperations.ZeroMemory(chunk); if (bytes.TryGetBuffer(out var held)) CryptographicOperations.ZeroMemory(held.AsSpan()); }
});
app.MapFallback((HttpContext context) => Problem(context,404,"NOT_FOUND"));
try { await app.RunAsync(); }
finally { if (actionStore is not null) await actionStore.DisposeAsync(); }
return 0;

static async Task Problem(HttpContext context,int status,string reason)
{
    context.Response.StatusCode=status;
    await context.Response.WriteAsJsonAsync(new { reasonToken=reason,correlationId=Guid.NewGuid().ToString("N") });
}
