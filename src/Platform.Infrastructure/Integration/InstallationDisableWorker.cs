using System.Data;
using Npgsql;
using Platform.Infrastructure.Persistence;

namespace Platform.Infrastructure.Integration;

internal sealed record InstallationDisableIssuer(string Issuer,string ClientId,string Audience,string AdminOrigin,string Realm,Guid ClientUuid,Guid CorrelationId);

// Internal orchestration only. The caller must independently authenticate the
// issuer profile and bind this callback to the immutable issuer identity, and
// enforce Vault metadata immutability. It is not a registered worker or API.
internal static class InstallationDisableWorker
{
    internal static async Task<bool> RunAuthorizedAsync(NpgsqlConnection connection,string workerRole,string applicationRole,Guid tenant,Guid installation,long revision,
        Func<InstallationDisableIssuer,CancellationToken,Task<bool>> disableIssuer,VaultKv2SecretStore vault,Func<bool> profileFresh,CancellationToken ct)
    {
        await DatabaseRoleGrants.ValidateInstallationDisableRuntimeSelfAsync(connection,workerRole,applicationRole,ct);
        return await RunCoreAsync(connection,tenant,installation,revision,disableIssuer,vault,profileFresh,ct);
    }

    internal static Task<bool> RunAsync(NpgsqlConnection connection,Guid tenant,Guid installation,long revision,
        Func<InstallationDisableIssuer,CancellationToken,Task<bool>> disableIssuer,VaultKv2SecretStore vault,CancellationToken ct)
        => RunCoreAsync(connection,tenant,installation,revision,disableIssuer,vault,() => true,ct);

    private static async Task<bool> RunCoreAsync(NpgsqlConnection connection,Guid tenant,Guid installation,long revision,
        Func<InstallationDisableIssuer,CancellationToken,Task<bool>> disableIssuer,VaultKv2SecretStore vault,Func<bool> profileFresh,CancellationToken ct)
    {
        if (profileFresh is null || !profileFresh()) return false;
        Guid operation,credential,generation,correlation; long token; string fingerprint; InstallationDisableIssuer issuer;
        await using (var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
        {
            await using var command=new NpgsqlCommand("SELECT * FROM platform.claim_installation_disable($1,$2,$3)",connection,transaction);
            command.Parameters.AddWithValue(tenant); command.Parameters.AddWithValue(installation); command.Parameters.AddWithValue(revision);
            await using (var reader=await command.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) return false;
                operation=reader.GetGuid(0); token=reader.GetInt64(1); credential=reader.GetGuid(2); generation=reader.GetGuid(3); fingerprint=reader.GetString(4);
                correlation=reader.GetGuid(11); issuer=new(reader.GetString(5),reader.GetString(6),reader.GetString(7),reader.GetString(8),reader.GetString(9),reader.GetGuid(10),correlation);
            }
            if (!profileFresh()) return false;
            try { await transaction.CommitAsync(ct); }
            catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",correlation,error); }
        }
        var binding=new VaultSecretBinding(credential,generation,"challenge",fingerprint);
        if (!profileFresh() || !await vault.RetirementPolicyIsSafeAsync(binding,ct) || !profileFresh()) return false;
        if (!await disableIssuer(issuer,ct) || !profileFresh()) return false;
        if (!await StageAsync("SELECT platform.mark_installation_issuer_revoked($1,$2,$3,$4)",issuer.ClientUuid)) return false;
        if (!await StageAsync("SELECT platform.begin_installation_vault_disable($1,$2,$3,$4,$5)",credential,generation))
        {
            using (await vault.ReadExactAsync(binding,1,ct)) { }
            if (!profileFresh()) return false;
            if (!await StageAsync("SELECT platform.record_installation_vault_binding_verified($1,$2,$3,$4,$5,$6)",credential,generation,fingerprint)) return false;
            if (!await StageAsync("SELECT platform.begin_installation_vault_disable($1,$2,$3,$4,$5)",credential,generation)) return false;
        }
        if (!profileFresh()) return false;
        if (!await vault.RetirementPolicyIsSafeAsync(binding,ct) || !profileFresh()) return false;
        var observation=await vault.ObserveRetirementAsync(binding,1,ct);
        if (!profileFresh()) return false;
        if (observation==VaultRetirementObservation.Present)
        {
            await vault.RetireExactAsync(binding,1,ct);
            if (!profileFresh()) return false;
            observation=await vault.ObserveRetirementAsync(binding,1,ct);
            if (!profileFresh()) return false;
        }
        if (observation!=VaultRetirementObservation.Retired) return false;
        if (!await vault.RetirementPolicyIsSafeAsync(binding,ct) || !profileFresh()) return false;
        if (!await StageAsync("SELECT platform.mark_installation_vault_retired($1,$2,$3,$4,$5)",credential,generation)) return false;
        return await StageAsync("SELECT platform.finish_installation_disable($1,$2,$3)");

        async Task<bool> StageAsync(string sql,params object[] args)
        {
            if (!profileFresh()) return false;
            await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await using var command=new NpgsqlCommand(sql,connection,transaction);
            command.Parameters.AddWithValue(tenant); command.Parameters.AddWithValue(operation); command.Parameters.AddWithValue(token);
            foreach (var arg in args) command.Parameters.AddWithValue(arg);
            if (await command.ExecuteScalarAsync(ct) is not true) return false;
            if (!profileFresh()) return false;
            try { await transaction.CommitAsync(ct); }
            catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",correlation,error); }
            return true;
        }
    }
}
