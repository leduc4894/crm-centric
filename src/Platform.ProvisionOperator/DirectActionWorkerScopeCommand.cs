using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using Platform.Infrastructure.Observability;
using Platform.Infrastructure.Secrets;

// This command only changes a tenant-bound worker mapping through the checked
// database function. Bootstrap of operator authority and login is separate.
internal static class DirectActionWorkerScopeCommand
{
    internal static async Task<int> RunAsync(string[] args)
    {
        var correlation = Guid.NewGuid();
        try
        {
            if (args.Length != 4 || !Guid.TryParseExact(args[1], "D", out var tenant) || tenant == Guid.Empty || tenant.ToString("D") != args[1]
                || args[2].Length is < 1 or > 63 || args[2].Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                || args[3] is not ("enable" or "disable")) return Failure("DIRECT_ACTION_SCOPE_ARGUMENT_INVALID", correlation);
            var path = Environment.GetEnvironmentVariable("Provision__DatabaseFile");
            if (string.IsNullOrEmpty(path)) return Failure("DIRECT_ACTION_SCOPE_CONFIGURATION_INVALID", correlation);
            var bytes = DirectWorkerSecretFile.Read(path);
            string value;
            try { value = new UTF8Encoding(false, true).GetString(bytes).TrimEnd('\r', '\n'); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            var settings = new NpgsqlConnectionStringBuilder(value);
            if (string.IsNullOrEmpty(settings.Host) || string.IsNullOrEmpty(settings.Database) || string.IsNullOrEmpty(settings.Username)
                || settings.SslMode != SslMode.VerifyFull || string.IsNullOrEmpty(settings.RootCertificate))
                return Failure("DIRECT_ACTION_SCOPE_CONFIGURATION_INVALID", correlation);
            await using var connection = new NpgsqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            await using var tx = await connection.BeginTransactionAsync();
            await using (var tenantSetting = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", connection, tx))
            { tenantSetting.Parameters.AddWithValue(tenant.ToString()); await tenantSetting.ExecuteNonQueryAsync(); }
            await using (var command = new NpgsqlCommand("SELECT platform.set_direct_action_worker_scope($1,$2,$3,$4)", connection, tx))
            {
                command.Parameters.AddWithValue(tenant); command.Parameters.AddWithValue(args[2]);
                command.Parameters.AddWithValue(args[3] == "enable"); command.Parameters.AddWithValue(correlation);
                await command.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
            Console.WriteLine(JsonSerializer.Serialize(new { status = args[3] == "enable" ? "enabled" : "disabled", correlationId = correlation }));
            return 0;
        }
        catch (Exception) { return Failure("DIRECT_ACTION_SCOPE_UNAVAILABLE", correlation); }
    }

    private static int Failure(string reason, Guid correlation)
    {
        ProcessDiagnostic.Write(Console.Error, "crm-provision-operator", "action_worker_scope_failed", correlation.ToString(), reason);
        return 1;
    }
}
