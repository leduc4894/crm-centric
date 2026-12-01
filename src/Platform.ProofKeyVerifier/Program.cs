using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Observability;
using Platform.Infrastructure.Secrets;

var correlation = Guid.NewGuid();
try
{
    if (args.Length != 4 || args.Any(a => !Guid.TryParseExact(a, "D", out var id) || id == Guid.Empty || id.ToString("D") != a))
        throw new ArgumentException();
    var ids = args.Select(Guid.Parse).ToArray();
    var db = DatabaseOptions.Parse(ReadText("DatabaseFile"));
    using var identity = new OpenBaoIdentity(new Uri(Setting("BaoOrigin")), null, Setting("AppRole"),
        ReadText("RoleIdFile"), ReadText("WrappingTokenFile"));
    await using var data = NpgsqlDataSource.Create(db.ConnectionString);
    var macKey = await File.ReadAllBytesAsync(Setting("MacKeyFile"));
    try
    {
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
