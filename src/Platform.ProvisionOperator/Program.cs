using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Infrastructure.Configuration;
using Platform.Infrastructure.Observability;
using Platform.Infrastructure.Secrets;

if (args.Length > 0 && args[0] == "action-worker-scope")
    return await DirectActionWorkerScopeCommand.RunAsync(args);

var correlation = Guid.NewGuid();
try
{
    if (args.Length != 4 || args[0] is not ("stage" or "apply" or "stage-outbound" or "apply-outbound") ||
        args.Skip(1).Any(s => !Guid.TryParseExact(s, "D", out var id) || id == Guid.Empty || id.ToString("D") != s))
        return Failure("PROVISION_INVALID");
    var ids = args.Skip(1).Select(Guid.Parse).ToArray();
    var settings = DatabaseOptions.Parse(ReadText("DatabaseFile"));
    await using var db = NpgsqlDataSource.Create(settings.ConnectionString);
    var apply = args[0] is "apply" or "apply-outbound";
    var direction = args[0] is "stage-outbound" or "apply-outbound" ? SecretDirection.Outbound : SecretDirection.Inbound;
    using var identity = apply ? new OpenBaoIdentity(new Uri(Setting("BaoOrigin")), null, Setting("AppRole"),
        ReadText("RoleIdFile"), ReadText("WrappingTokenFile")) : null;
    var mac = Read("MacKeyFile");
    try
    {
        var key = Read("ProvisionedKeyFile");
        try
        {
            if (key.Length == 0 || direction == SecretDirection.Inbound && key.Length < 32 || mac.Length < 32) return Failure("PROVISION_INVALID");
            var service = new OperatorProvisioning(db, (tenant, installation, direction) =>
                new OpenBaoSecretStore(identity!, tenant, installation, direction, NullLogger<OpenBaoSecretStore>.Instance), mac);
            var result = await service.RunAsync(ids[0], ids[1], ids[2], key, apply, default, direction);
            correlation = result.CorrelationId;
            if (result.Reason != "OK" || result.Reference is not { } reference) return Failure(result.Reason);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = result.State,
                correlationId = correlation,
                operationId = ids[2],
                referenceId = reference.Id
            }));
            return 0;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
    finally { CryptographicOperations.ZeroMemory(mac); }
}
catch (ProvisionFileTooLargeException) { return Failure("PROVISION_FILE_TOO_LARGE"); }
catch (Exception) { return Failure("PROVISION_CONFIGURATION_UNAVAILABLE"); }

int Failure(string reason)
{
    ProcessDiagnostic.Write(Console.Error, "crm-provision-operator", "provision_failed", correlation.ToString(), reason);
    return 1;
}

static string Setting(string name) => Environment.GetEnvironmentVariable("Provision__" + name)
    is { Length: > 0 } setting ? setting : throw new ArgumentException();
static byte[] Read(string name)
{
    var path = Setting(name);
    if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(path)) throw new ArgumentException();
    using var stream = File.OpenRead(path);
    var mode = File.GetUnixFileMode(stream.SafeFileHandle);
    if ((mode & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0 || !mode.HasFlag(UnixFileMode.UserRead))
        throw new UnauthorizedAccessException();
    const int maxBytes = 256 * 1024;
    var length = stream.Length;
    if (length > maxBytes) throw new ProvisionFileTooLargeException();
    var bytes = new byte[length];
    stream.ReadExactly(bytes);
    if (stream.ReadByte() != -1) throw new IOException();
    return bytes;
}
static string ReadText(string name)
{
    var bytes = Read(name);
    try { return Encoding.UTF8.GetString(bytes).TrimEnd('\r', '\n'); }
    finally { CryptographicOperations.ZeroMemory(bytes); }
}

file sealed class ProvisionFileTooLargeException : Exception;
