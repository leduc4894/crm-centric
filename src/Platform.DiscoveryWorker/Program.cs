using System.Text.Json;
using Npgsql;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Observability;

var correlation = Guid.NewGuid();
if (args.FirstOrDefault() is "challenge-prepare" or "challenge-poll" or "restart-challenge")
    return await ChallengeCommand.RunAsync(args);
if (args.FirstOrDefault() == "reconcile-revocation")
    return await ReconcileRevocationAsync(args, correlation);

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
    var policy = EndpointPolicy.ForInstallationWorker(Environment.GetEnvironmentVariable("Integrations__PrivateHttpsNetworks"));
    var worker = new DiscoveryWorker(source, policy, namespaces);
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


static async Task<int> ReconcileRevocationAsync(string[] arguments, Guid correlation)
{
    try
    {
        if (arguments.Length != 2 || !Guid.TryParseExact(arguments[1], "D", out var tenant)
            || tenant == Guid.Empty || tenant.ToString() != arguments[1])
            throw new ArgumentException();
        var path = Environment.GetEnvironmentVariable("Revocation__DatabaseFile");
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException();
        var database = DatabaseOptions.Parse((await File.ReadAllTextAsync(path)).TrimEnd('\r','\n'));
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using var scope = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", connection, tx);
        scope.Parameters.AddWithValue(tenant.ToString());
        await scope.ExecuteScalarAsync();
        await using var command = new NpgsqlCommand("SELECT platform.reconcile_publisher_revocation($1)", connection, tx);
        command.Parameters.AddWithValue(tenant);
        var outcome = await command.ExecuteScalarAsync();
        if (outcome is not ("REVOCATION_APPLIED" or "REVOCATION_RETRY" or "REVOCATION_IDLE"))
            throw new InvalidOperationException();
        await tx.CommitAsync();
        ProcessDiagnostic.Write(Console.Out, "crm-revocation", "reconciliation_poll", correlation.ToString(), status:(string)outcome);
        return 0;
    }
    catch (Exception error)
    {
        var reason = error is ArgumentException ? "REVOCATION_CONFIGURATION_INVALID" : "REVOCATION_RECONCILIATION_UNAVAILABLE";
        ProcessDiagnostic.Write(Console.Error, "crm-revocation", "reconciliation_failed", correlation.ToString(), reasonToken:reason);
        return 1;
    }
}
