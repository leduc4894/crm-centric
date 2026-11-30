using System.Data;
using System.Text.RegularExpressions;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Trusted operator path; UUID must come from the independently verified issuer
// provisioning result. This records identity, not receiver/issuer attestation.
internal static class InstallationIssuerBinding
{
    internal static async Task<bool> RegisterAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid generation,string issuer,string client,string audience,
        string adminOrigin,string realm,Guid clientUuid,Guid correlation,CancellationToken ct)
    {
        if (tenant==Guid.Empty || installation==Guid.Empty || generation==Guid.Empty || clientUuid==Guid.Empty || correlation==Guid.Empty ||
            string.IsNullOrWhiteSpace(client) || client.Length>512 || client.Any(char.IsControl) || string.IsNullOrWhiteSpace(audience) || audience.Length>2048 || audience.Any(char.IsControl) ||
            realm is "." or ".." || !Regex.IsMatch(realm ?? "","\\A[a-zA-Z0-9._-]{1,128}\\z",RegexOptions.CultureInvariant) ||
            !Uri.TryCreate(adminOrigin,UriKind.Absolute,out var origin) || origin.Scheme!=Uri.UriSchemeHttps || origin.UserInfo.Length!=0 || origin.AbsolutePath!="/" || origin.Query.Length!=0 || origin.Fragment.Length!=0)
            return false;
        try
        {
            if (InstallationManifestProjection.Origin(origin)!=adminOrigin || issuer!=adminOrigin+"/realms/"+realm) return false;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or ManifestFetchException) { return false; }
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await using (var tenantCommand=new NpgsqlCommand("SELECT set_config('crm.tenant_id',@tenant,true)",connection,transaction))
        { tenantCommand.Parameters.AddWithValue("tenant",tenant.ToString()); await tenantCommand.ExecuteNonQueryAsync(ct); }
        await using (var installationCommand=new NpgsqlCommand("SELECT id FROM platform.installations WHERE tenant_id=@tenant AND id=@installation FOR UPDATE",connection,transaction))
        {
            installationCommand.Parameters.AddWithValue("tenant",tenant); installationCommand.Parameters.AddWithValue("installation",installation);
            if (await installationCommand.ExecuteScalarAsync(ct) is not Guid) return false;
        }
        var trust=await IntegrationReceiverTrustStore.ReadLockedAsync(connection,transaction,ct); if (trust is null) return false;
        var result=await RegisterLockedAsync(connection,transaction,tenant,installation,generation,issuer,client,audience,adminOrigin,realm!,clientUuid,correlation,trust,ct);
        try { await transaction.CommitAsync(ct); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",correlation,error); }
        return result;
    }

    internal static async Task<bool> RegisterLockedAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,Guid tenant,Guid installation,
        Guid generation,string issuer,string client,string audience,string adminOrigin,string realm,Guid clientUuid,Guid correlation,
        VersionedIntegrationReceiverTrust trust,CancellationToken ct)
    {
        var bindings=trust.Snapshot.Bindings.Where(b => b.Active && b.Issuer==issuer && b.ClientId==client && b.Audience==audience &&
            b.TenantId==tenant && b.InstallationId==installation && b.GenerationId==generation).Take(2).ToArray();
        if (bindings.Length!=1 || !trust.Snapshot.Receivers.Any(r => r.Id==bindings[0].ReceiverId && r.Active)) return false;
        await using var command=new NpgsqlCommand("SELECT platform.register_installation_issuer_binding(@tenant,@installation,@generation,@receiver,@revision,@issuer,@client,@audience,@origin,@realm,@uuid,@correlation)",connection,transaction);
        command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("installation",installation); command.Parameters.AddWithValue("generation",generation);
        command.Parameters.AddWithValue("receiver",bindings[0].ReceiverId); command.Parameters.AddWithValue("revision",trust.Revision); command.Parameters.AddWithValue("issuer",issuer);
        command.Parameters.AddWithValue("client",client); command.Parameters.AddWithValue("audience",audience); command.Parameters.AddWithValue("origin",adminOrigin);
        command.Parameters.AddWithValue("realm",realm); command.Parameters.AddWithValue("uuid",clientUuid); command.Parameters.AddWithValue("correlation",correlation);
        return await command.ExecuteScalarAsync(ct) is true;
    }
}
