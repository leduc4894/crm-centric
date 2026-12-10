using Npgsql;
using Platform.Infrastructure.Integrations;
using Platform.Api.Integrations;
using Platform.Api.Operations;
using Platform.Api.Identity;
using Platform.Api.Crm;
using Microsoft.EntityFrameworkCore;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Observability;
using System.Diagnostics;

var builder = WebApplication.CreateBuilder(args);
PlatformLogging.Configure(builder.Logging, "crm-api");
try
{
    DirectCredentialWorkerRegistration.Add(builder.Services,builder.Configuration);
    DirectProjectionWorkerRegistration.Add(builder.Services,builder.Configuration);
    DirectActionWorkerRegistration.Add(builder.Services,builder.Configuration);
}
catch (InvalidOperationException ex)
{
    var reason=ex.Message switch { "DIRECT_RESTORE_FENCE_REQUIRED" => "DIRECT_RESTORE_FENCE_REQUIRED",
        "DIRECT_PROJECTION_CONFIGURATION_INVALID" => "DIRECT_PROJECTION_CONFIGURATION_INVALID",
        "DIRECT_ACTION_WORKER_CONFIGURATION_INVALID" => "DIRECT_ACTION_WORKER_CONFIGURATION_INVALID", _ => "DIRECT_WORKER_CONFIGURATION_INVALID" };
    ProcessDiagnostic.Write(Console.Error,"crm-api","configuration_failed",Guid.NewGuid().ToString("N"),reasonToken:reason);
    return 1;
}
builder.Services.AddDbContext<PlatformDbContext>((services, options) =>
{
    var configuration = services.GetRequiredService<IConfiguration>();
    var database = DatabaseOptions.Parse(configuration.GetConnectionString("Platform"));
    options.UseNpgsql(database.ConnectionString, provider =>
        provider.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema));
});
builder.Services.AddSingleton<DirectReviewDecryptor>();
builder.Services.AddSingleton<DirectEventIngressHost>();
builder.Services.AddHostedService(services=>services.GetRequiredService<DirectEventIngressHost>());
builder.Services.AddScoped<DatabaseReadiness>();
builder.Services.AddHealthChecks().AddCheck<OpenBaoIntegrationReadiness>("openbao-integration", tags: ["integration"]);
builder.Services.AddPlatformAuthentication(builder.Configuration);
builder.Services.AddKeyedSingleton<NpgsqlDataSource>(nameof(ApprovalVerifier), (services, _) =>
    NpgsqlDataSource.Create(DatabaseOptions.Parse(
        services.GetRequiredService<IConfiguration>().GetConnectionString("ApprovalVerifier")).ConnectionString));
builder.Services.AddSingleton(services =>
    new ApprovalVerifier(services.GetRequiredKeyedService<NpgsqlDataSource>(nameof(ApprovalVerifier))));
var app = builder.Build();
var approvalHost = app.Configuration["Integrations:ServiceRole"] == "approval-verifier";

try
{
    // Validate after host configuration is complete, before any listener starts.
    DatabaseOptions.Parse(app.Configuration.GetConnectionString("Platform"));
    if (approvalHost) DatabaseOptions.Parse(app.Configuration.GetConnectionString("ApprovalVerifier"));
    else if (app.Configuration.GetConnectionString("ApprovalVerifier") is not null ||
        !string.IsNullOrEmpty(app.Configuration["Integrations:ServiceRole"])) throw new ArgumentException();

}
catch (ArgumentException)
{
    using var activity = Activity.Current is null ? new Activity("crm-api.configuration").SetIdFormat(ActivityIdFormat.W3C).Start() : null;
    ProcessDiagnostic.Write(Console.Error, "crm-api", "configuration_failed", Guid.NewGuid().ToString("N"),
        reasonToken: "DATABASE_CONFIGURATION_INVALID");
    await app.DisposeAsync();
    return 1;
}

try
{
    OidcOptions.Parse(app.Configuration, app.Environment);
}
catch (ArgumentException)
{
    using var activity = Activity.Current is null ? new Activity("crm-api.configuration").SetIdFormat(ActivityIdFormat.W3C).Start() : null;
    ProcessDiagnostic.Write(Console.Error, "crm-api", "configuration_failed", Guid.NewGuid().ToString("N"),
        reasonToken: "OIDC_CONFIGURATION_INVALID");
    await app.DisposeAsync();
    return 1;
}

using (var activity = Activity.Current is null ? new Activity("crm-api.startup").SetIdFormat(ActivityIdFormat.W3C).Start() : null)
using (PlatformLogging.BeginOperation(app.Logger, "crm-api", "startup", Guid.NewGuid().ToString("N")))
    app.Logger.LogInformation("Application configured");

app.UseOperationalErrors();
System.Net.IPAddress.TryParse(app.Configuration["Invites:TrustedTlsProxy"], out var trustedTlsProxy);
var automaticForwarding = string.Equals(app.Configuration["FORWARDEDHEADERS_ENABLED"], "true", StringComparison.OrdinalIgnoreCase);
System.Net.IPAddress.TryParse(app.Configuration["DirectCredentials:TrustedTlsProxy"], out var credentialTlsProxy);
app.Use(async (context, next) =>
{
    var segments = context.Request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
    var credentialPath = segments.Length >= 6 &&
        segments[0].Equals("api", StringComparison.OrdinalIgnoreCase) &&
        segments[1].Equals("v1", StringComparison.OrdinalIgnoreCase) &&
        segments[2].Equals("integrations", StringComparison.OrdinalIgnoreCase) &&
        segments[3].Equals("connections", StringComparison.OrdinalIgnoreCase) &&
        (segments[5].Equals("credentials", StringComparison.OrdinalIgnoreCase) ||
         segments[5].Equals("credential-operations", StringComparison.OrdinalIgnoreCase));
    if (credentialPath)
    {
        if (automaticForwarding)
        {
            await OperationalErrors.WriteProblemAsync(context, 503, "TLS_CONFIGURATION_INVALID", context.RequestAborted);
            return;
        }
        var peer = context.Connection.RemoteIpAddress;
        var viaTlsProxy = credentialTlsProxy is not null && peer?.MapToIPv6().Equals(credentialTlsProxy.MapToIPv6()) == true &&
            context.Request.Headers["X-Forwarded-Proto"] is { Count: 1 } proto && proto[0] == "https";
        if (!context.Request.IsHttps && !viaTlsProxy)
        {
            await OperationalErrors.WriteProblemAsync(context, 400, "HTTPS_REQUIRED", context.RequestAborted);
            return;
        }
    }
    await next();
});
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/v1/invites"))
    {
        // The host's automatic forwarding can rewrite both scheme and peer before this middleware.
        if (automaticForwarding)
        {
            await OperationalErrors.WriteProblemAsync(context, 503, "TLS_CONFIGURATION_INVALID", context.RequestAborted);
            return;
        }
        var peer = context.Connection.RemoteIpAddress;
        var viaTlsProxy = trustedTlsProxy is not null && peer?.MapToIPv6().Equals(trustedTlsProxy.MapToIPv6()) == true
            && context.Request.Headers["X-Forwarded-Proto"] is { Count: 1 } proto && proto[0] == "https";
        var local = app.Environment.IsEnvironment("Testing") || (app.Environment.IsDevelopment() && peer is not null && System.Net.IPAddress.IsLoopback(peer));
        if (!local && !context.Request.IsHttps && !viaTlsProxy)
        {
            await OperationalErrors.WriteProblemAsync(context, 400, "HTTPS_REQUIRED", context.RequestAborted);
            return;
        }
    }
    await next();
});
app.UseAuthentication();
app.UseAuthorization();

if (approvalHost)
{
    app.MapApprovalVerifier(app.Configuration["Integrations:InstallationProtocol"]);
    app.Run();
    return 0;
}

app.MapOperationalEndpoints();
app.MapTenantEndpoints();
app.MapDefaultOrganizationEndpoint();
app.MapMembershipEndpoints();
app.MapInviteEndpoints();
app.MapAuditEndpoints();
app.MapContactEndpoints();
app.MapTagEndpoints();
app.MapTimelineEndpoints();
app.MapCustomFieldEndpoints();
app.MapDirectConnectionEndpoints();
app.MapDirectConnectionLifecycleEndpoints();
app.MapDirectEventCatalogEndpoints();
app.MapDirectEventReviewEndpoints();
app.MapDirectEventIngressEndpoints();
app.MapDirectActionCatalogEndpoints();
app.MapDirectActionDeliveryEndpoints();
app.MapDirectCredentialEndpoints();
app.MapInstallationEndpoints(app.Configuration["Integrations:InstallationProtocol"]);
app.Run();
return 0;

public partial class Program;
