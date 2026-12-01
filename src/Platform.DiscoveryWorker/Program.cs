using System.Text.Json;
using Npgsql;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Observability;

var correlation = Guid.NewGuid();
if (!string.Equals(Environment.GetEnvironmentVariable("Integrations__InstallationProtocol"), "enabled", StringComparison.Ordinal))
{
    ProcessDiagnostic.Write(Console.Out, "crm-discovery", "discovery_disabled", correlation.ToString(), status: "disabled");
    return 0;
}

try
{
    if (args.Length != 1 || !Guid.TryParseExact(args[0], "D", out var tenant) || tenant == Guid.Empty)
        throw new ArgumentException();
    var database = DatabaseOptions.Parse(Environment.GetEnvironmentVariable("ConnectionStrings__DiscoveryVerifier"));
    var configured = Environment.GetEnvironmentVariable("Discovery__EventNamespaces");
    var namespaces = configured == null ? new Dictionary<string,string>() :
        JsonSerializer.Deserialize<Dictionary<string,string>>(configured) ?? throw new ArgumentException();
    if (namespaces.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)))
        throw new ArgumentException();
    await using var source = NpgsqlDataSource.Create(database.ConnectionString);
    var worker = new DiscoveryWorker(source, new EndpointPolicy(), namespaces);
    var outcome = await worker.ProcessAsync(tenant, CancellationToken.None, correlation);
    if (outcome is "INSTALLATION_STAGED" or "DISCOVERY_IDLE" or "DISCOVERY_RETRY_PENDING" or "INSTALLATION_STALE")
        ProcessDiagnostic.Write(Console.Out, "crm-discovery", "discovery_poll", correlation.ToString(), status: outcome);
    else
        ProcessDiagnostic.Write(Console.Error, "crm-discovery", "discovery_rejected", correlation.ToString(), reasonToken: outcome);
    return 0;
}
catch (Exception error)
{
    var reason = error is JsonException or ArgumentException ? "DISCOVERY_CONFIGURATION_INVALID" : "DISCOVERY_WORKER_UNAVAILABLE";
    ProcessDiagnostic.Write(Console.Error, "crm-discovery", "discovery_failed", correlation.ToString(), reasonToken: reason);
    return 1;
}
