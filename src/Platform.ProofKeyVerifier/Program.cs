using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Observability;
using Platform.Infrastructure.Secrets;

var correlation = Guid.NewGuid();
try
{
    var outbound = args.Length == 4 && args[0] == "outbound";
    var identifiers = outbound ? args[1..] : args;
    if (args.Length != 4 || identifiers.Any(a => !Guid.TryParseExact(a, "D", out var id) || id == Guid.Empty || id.ToString("D") != a))
        throw new ArgumentException();
    var ids = identifiers.Select(Guid.Parse).ToArray();
    var db = DatabaseOptions.Parse(ReadText("DatabaseFile"));
    using var identity = new OpenBaoIdentity(new Uri(Setting("BaoOrigin")), null, Setting("AppRole"),
        ReadText("RoleIdFile"), ReadText("WrappingTokenFile"));
    await using var data = NpgsqlDataSource.Create(db.ConnectionString);
    var macKey = await File.ReadAllBytesAsync(Setting("MacKeyFile"));
    try
    {
        if (outbound)
        {
            var endpoints = EndpointPolicy.ForInstallationWorker(Environment.GetEnvironmentVariable("Integrations__PrivateHttpsNetworks"));
            var service = new OutboundProofVerifier(data, endpoints, (t, i, direction) =>
                new OpenBaoSecretStore(identity, t, i, direction, NullLogger<OpenBaoSecretStore>.Instance), macKey);
            var result = await service.VerifyAsync(ids[0], ids[1], ids[2], default);
            var success = result.State == "active";
            ProcessDiagnostic.Write(success ? Console.Out : Console.Error, "crm-outbound-proof", "verification",
                result.CorrelationId.ToString(), result.Reason, result.State);
            return success ? 0 : 1;
        }
        var verifier = new PendingProofKeyVerifier(data, (t, i, direction) =>
            new OpenBaoSecretStore(identity, t, i, direction, NullLogger<OpenBaoSecretStore>.Instance), macKey);
        var key = await File.ReadAllBytesAsync(Setting("ProvisionedKeyFile"));
        try
        {
            var result = await verifier.ConfirmAsync(ids[0], ids[1], ids[2], ids[3], key, default);
            var success = result.State == "proof_ready";
            ProcessDiagnostic.Write(success ? Console.Out : Console.Error, "crm-proof-key", "confirmation",
                result.CorrelationId.ToString(), success ? null : result.Reason, result.State);
            return success ? 0 : 1;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
    finally { CryptographicOperations.ZeroMemory(macKey); }
}
catch (Exception)
{
    ProcessDiagnostic.Write(Console.Error, "crm-proof-key", "confirmation_failed", correlation.ToString(),
        reasonToken: "PROOF_KEY_VERIFIER_UNAVAILABLE");
    return 1;
}

static string Setting(string name) =>
    Environment.GetEnvironmentVariable("ProofKey__" + name) is { Length: > 0 } value ? value : throw new ArgumentException();
static string ReadText(string name) => File.ReadAllText(Setting(name)).TrimEnd('\r', '\n');
