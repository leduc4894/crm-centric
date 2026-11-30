using System.Data;
using Npgsql;
using Platform.Infrastructure.Persistence;

namespace Platform.Infrastructure.Integration;

internal sealed record PreparationRetirementResult(string Reason, Guid CorrelationId);

internal static class InstallationPreparationRetirement
{
    private sealed record Effect(Guid Disable, Guid Generation, VaultSecretBinding Binding, string Observation,
        string? AdminOrigin, string? Realm, string? Audience);

    internal static Task<PreparationRetirementResult> RunAsync(NpgsqlConnection connection,string role,string applicationRole,
        Guid tenant,Guid installation,long revision,VaultKv2SecretStore vault,KeycloakClientDisable issuer,
        string origin,string realm,string adminToken,Func<bool> profileFresh,CancellationToken ct) =>
        RunCoreAsync(connection,role,applicationRole,tenant,installation,revision,vault,
            (target,token)=>InstallationDisableIssuerAdapter.DisableAsync(target,origin,realm,issuer,adminToken,token),profileFresh,ct);

    internal static async Task<PreparationRetirementResult> RunCoreAsync(NpgsqlConnection connection,string role,string applicationRole,
        Guid tenant,Guid installation,long revision,VaultKv2SecretStore vault,Func<InstallationDisableIssuer,CancellationToken,Task<bool>> disable,
        Func<bool> profileFresh,CancellationToken ct)
    {
        var correlation=Guid.NewGuid();
        try
        {
            // Each transaction ends before making any provider call. A subsequent invocation
            // resumes from the first outstanding observation even after an ambiguous commit.
            for (var step=0;step<32 && profileFresh();step++)
            {
                Effect? effect=null;
                string? sourcePin;
                await using (var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
                {
                    await SelectTenantAsync(transaction);
                    await using (var advance=new NpgsqlCommand("SELECT set_config('crm.retirement_advance','on',true)",connection,transaction))
                        await advance.ExecuteNonQueryAsync(ct);
                    await using var command=Command("SELECT * FROM platform.next_preparation_retirement($1,$2,$3)",transaction);
                    await using var reader=await command.ExecuteReaderAsync(ct);
                    if (!await reader.ReadAsync(ct)) return new("INSTALL_RETIREMENT_GUARD_REJECTED",correlation);
                    correlation=reader.GetGuid(1);
                    var observation=reader.GetString(6);
                    if (observation=="generation_vault_remediation") return new("INSTALL_RETIREMENT_GENERATION_REMEDIATION",correlation);
                    if (observation!="observed") effect=new(reader.GetGuid(0),reader.GetGuid(2),
                        new(reader.GetGuid(3),reader.GetGuid(2),reader.GetString(4),reader.GetString(5)),observation,
                        reader.IsDBNull(7)?null:reader.GetString(7),reader.IsDBNull(8)?null:reader.GetString(8),reader.IsDBNull(9)?null:reader.GetString(9));
                    await reader.DisposeAsync();
                    await using var pin=new NpgsqlCommand("SELECT nullif(current_setting('crm.selected_vault_pin',true),'')",connection,transaction);
                    sourcePin=await pin.ExecuteScalarAsync(ct) as string;
                    await transaction.CommitAsync(ct);
                }
                if (!profileFresh()) break;
                if (effect is null || effect.Observation!="client_disabled")
                {
                    if (sourcePin is null || sourcePin!=await vault.ReadProviderPinAsync(ct)) return new("INSTALL_RETIREMENT_VAULT_MISMATCH",correlation);
                    if (effect is null) return new("INSTALL_RETIREMENT_OBSERVED",correlation);
                }
                if (effect.Observation=="client_disabled")
                {
                    var target=new InstallationDisableIssuer(effect.AdminOrigin+"/realms/"+effect.Realm,
                        KeycloakClientProvision.ClientIdFor(installation,effect.Generation,effect.Audience!),effect.Audience!,
                        effect.AdminOrigin!,effect.Realm!,effect.Binding.OperationId,correlation);
                    if (!await disable(target,ct)) return new("INSTALL_RETIREMENT_ISSUER_UNKNOWN",correlation);
                }
                else
                {
                    if (!await vault.RetirementPolicyIsSafeAsync(effect.Binding,ct)) return new("INSTALL_RETIREMENT_PROVIDER_UNAVAILABLE",correlation);
                    if (effect.Observation=="vault_bound_v1")
                    {
                        using var verified=await vault.ReadExactAsync(effect.Binding,1,ct);
                    }
                    else if (effect.Observation=="vault_retired_v1")
                    {
                        var state=await vault.ObserveRetirementAsync(effect.Binding,1,ct);
                        if (state==VaultRetirementObservation.Present && profileFresh())
                        {
                            await vault.RetireExactAsync(effect.Binding,1,ct);
                            state=await vault.ObserveRetirementAsync(effect.Binding,1,ct);
                        }
                        if (state!=VaultRetirementObservation.Retired || !await vault.RetirementPolicyIsSafeAsync(effect.Binding,ct))
                            return new("INSTALL_RETIREMENT_PROVIDER_UNAVAILABLE",correlation);
                    }
                    else return new("INSTALL_RETIREMENT_GUARD_REJECTED",correlation);
                }
                if (effect.Observation!="client_disabled" && sourcePin!=await vault.ReadProviderPinAsync(ct))
                    return new("INSTALL_RETIREMENT_VAULT_MISMATCH",correlation);
                if (!profileFresh()) break;
                await using var write=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
                await SelectTenantAsync(write);
                if (effect.Observation!="client_disabled")
                {
                    await using var pin=new NpgsqlCommand("SELECT set_config('crm.retirement_provider_pin',$1,true)",connection,write);
                    pin.Parameters.AddWithValue(sourcePin!);
                    await pin.ExecuteNonQueryAsync(ct);
                }
                await using var record=Command("SELECT platform.record_preparation_retirement($1,$2,$3,$4,$5,$6,$7,$8,$9)",write);
                record.Parameters.AddWithValue(effect.Disable);
                record.Parameters.AddWithValue(effect.Generation);
                record.Parameters.AddWithValue(effect.Binding.OperationId);
                record.Parameters.AddWithValue(effect.Binding.Purpose);
                record.Parameters.AddWithValue(effect.Binding.Fingerprint);
                record.Parameters.AddWithValue(effect.Observation);
                if (await record.ExecuteScalarAsync(ct) is not true || !profileFresh()) return new("INSTALL_RETIREMENT_PENDING",correlation);
                await write.CommitAsync(ct);
            }
            return new("INSTALL_RETIREMENT_PENDING",correlation);
        }
        catch (Exception error) when (error is VaultSecretException or KeycloakClientDisableException)
        {
            return new("INSTALL_RETIREMENT_PROVIDER_UNAVAILABLE",correlation);
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            return new("INSTALL_RETIREMENT_STORE_UNAVAILABLE",correlation);
        }

        async Task SelectTenantAsync(NpgsqlTransaction transaction)
        {
            await DatabaseRoleGrants.ValidatePreparationRetirementAsync(connection,transaction,role,applicationRole,ct);
            await using var select=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",connection,transaction);
            select.Parameters.AddWithValue(tenant.ToString());
            await select.ExecuteNonQueryAsync(ct);
        }

        NpgsqlCommand Command(string sql,NpgsqlTransaction transaction)
        {
            var command=new NpgsqlCommand(sql,connection,transaction);
            command.Parameters.AddWithValue(tenant);
            command.Parameters.AddWithValue(installation);
            command.Parameters.AddWithValue(revision);
            return command;
        }
    }
}
