using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Observability;
using Platform.Infrastructure.Secrets;

internal static class ChallengeCommand
{
    internal static async Task<int> RunAsync(string[] args)
    {
        var correlation = Guid.NewGuid();
        if (Environment.GetEnvironmentVariable("Integrations__InstallationProtocol") != "enabled")
        {
            ProcessDiagnostic.Write(Console.Out, "crm-challenge", "challenge_disabled", correlation.ToString(), status: "disabled");
            return 0;
        }
        try
        {
            var restart = args[0] == "restart-challenge";
            if (args.Length != (restart ? 5 : 2)) throw new ArgumentException();
            var ids = args.Skip(1).Select(ParseId).ToArray();
            var prepare = args[0] == "challenge-prepare";
            var prefix = restart ? "ChallengeRestart__" : prepare ? "ChallengePrepare__" : "ChallengeDispatch__";
            string Setting(string name) => Environment.GetEnvironmentVariable(prefix + name) is { Length: > 0 } value
                ? value : throw new ArgumentException();
            string Read(string name) => File.ReadAllText(Setting(name)).TrimEnd('\r', '\n');
            var db = DatabaseOptions.Parse(Read("DatabaseFile"));
            await using var source = NpgsqlDataSource.Create(db.ConnectionString);
            ChallengeOutcome outcome;
            if (restart) outcome = await RestartAsync(source, ids, correlation);
            else if (prepare)
            {
                using var identity = new OpenBaoIdentity(new Uri(Setting("BaoOrigin")), null, Setting("AppRole"), Read("RoleIdFile"), Read("WrappingTokenFile"));
                var mac = await File.ReadAllBytesAsync(Setting("MacKeyFile"));
                try
                {
                    var worker = new InstallationChallengePreparer(source, (tenant, installation, direction) =>
                        new OpenBaoSecretStore(identity, tenant, installation, direction, NullLogger<OpenBaoSecretStore>.Instance), mac);
                    outcome = await worker.ProcessAsync(ids[0], CancellationToken.None);
                }
                finally { CryptographicOperations.ZeroMemory(mac); }
            }
            else
            {
                var policy = EndpointPolicy.ForInstallationWorker(Environment.GetEnvironmentVariable("Integrations__PrivateHttpsNetworks"));
                outcome = await new InstallationChallengeWorker(source, policy).ProcessAsync(ids[0], CancellationToken.None);
            }
            var success = outcome.Reason is "CHALLENGE_PREPARED" or "CHALLENGE_IDLE" or "CHALLENGE_RETRY_PENDING" or "CHALLENGE_STALE" or "INSTALLATION_ACTIVATED" or "CHALLENGE_RESTARTED";
            ProcessDiagnostic.Write(success ? Console.Out : Console.Error, "crm-challenge", restart ? "challenge_restart" : prepare ? "challenge_prepare" : "challenge_poll",
                outcome.CorrelationId.ToString(), success ? null : outcome.Reason, outcome.Reason, outcome.OperationId);
            return success ? 0 : 1;
        }
        catch (Exception error)
        {
            ProcessDiagnostic.Write(Console.Error, "crm-challenge", "challenge_worker_failed", correlation.ToString(),
                reasonToken: error is ArgumentException or FormatException ? "CHALLENGE_CONFIGURATION_INVALID" : "CHALLENGE_WORKER_UNAVAILABLE");
            return 1;
        }
    }

    private static Guid ParseId(string value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString() == value ? id : throw new ArgumentException();

    private static async Task<ChallengeOutcome> RestartAsync(NpgsqlDataSource source, Guid[] ids, Guid correlation)
    {
        await using var conn = await source.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var scope = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", conn, tx);
        scope.Parameters.AddWithValue(ids[0].ToString());
        await scope.ExecuteScalarAsync();
        await using var restart = new NpgsqlCommand("SELECT * FROM platform.restart_initial_challenge($1,$2,$3,$4,$5,$6)", conn, tx);
        foreach (var id in ids) restart.Parameters.AddWithValue(id);
        restart.Parameters.AddWithValue(RandomNumberGenerator.GetBytes(32));
        restart.Parameters.AddWithValue(correlation);
        ChallengeOutcome result;
        await using (var row = await restart.ExecuteReaderAsync())
            result = await row.ReadAsync() ? new(row.GetString(1), row.IsDBNull(0) ? ids[1] : row.GetGuid(0), correlation) : new("CHALLENGE_RESTART_INELIGIBLE", ids[1], correlation);
        await tx.CommitAsync();
        return result;
    }
}
