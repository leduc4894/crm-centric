using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Internal, unregistered Vault bookkeeping. Completion does not prove receiver
// or issuer revocation and never changes the installation to inactive.
internal static class InstallationCredentialRetirement
{
    internal static async Task<bool> RetireAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid operation,string issuer,string subject,
        VaultKv2SecretStore provider,CancellationToken ct)
    {
        Guid generation,correlation; string fingerprint;
        await using (var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
        {
            await using var begin=new NpgsqlCommand("SELECT * FROM platform.begin_installation_vault_retirement(@tenant,@installation,@operation,@issuer,@subject)",connection,transaction);
            begin.Parameters.AddWithValue("tenant",tenant); begin.Parameters.AddWithValue("installation",installation); begin.Parameters.AddWithValue("operation",operation);
            begin.Parameters.AddWithValue("issuer",issuer); begin.Parameters.AddWithValue("subject",subject);
            await using (var reader=await begin.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) return false;
                generation=reader.GetGuid(0); fingerprint=reader.GetString(1); correlation=reader.GetGuid(2);
            }
            try { await transaction.CommitAsync(ct); }
            catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",correlation,error); }
        }
        await provider.RetireExactAsync(new(operation,generation,"challenge",fingerprint),1,ct);
        await using (var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
        {
            await using var finish=new NpgsqlCommand("SELECT platform.finish_installation_vault_retirement(@tenant,@installation,@operation,@issuer,@subject)",connection,transaction);
            finish.Parameters.AddWithValue("tenant",tenant); finish.Parameters.AddWithValue("installation",installation); finish.Parameters.AddWithValue("operation",operation);
            finish.Parameters.AddWithValue("issuer",issuer); finish.Parameters.AddWithValue("subject",subject);
            if (await finish.ExecuteScalarAsync(ct) is not true) return false;
            try { await transaction.CommitAsync(ct); }
            catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",correlation,error); }
        }
        return true;
    }
}
