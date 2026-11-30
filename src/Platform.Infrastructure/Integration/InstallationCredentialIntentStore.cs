using System.Data;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record CredentialIntent(Guid OperationId,Guid GenerationId,long ApprovalRevision,string Fingerprint,string State,long? VaultVersion,Guid CorrelationId)
{
    public override string ToString() => nameof(CredentialIntent);
}

// Internal only. Proof verification and the intent effect share one transaction;
// no key is generated and no provider network call happens here.
internal static class InstallationCredentialIntentStore
{
    internal static async Task<CredentialIntent?> PrepareAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,
        string issuer,string subject,Guid correlation,CancellationToken ct,bool issuerWorker=false,string? providerPin=null)
    {
        if (tenant==Guid.Empty || installation==Guid.Empty || work==Guid.Empty || token<=0 || correlation==Guid.Empty ||
            string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject))
            throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",Guid.NewGuid(),new ArgumentException());
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await SetProviderPinAsync(connection,transaction,"challenge",providerPin,ct);
        var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct,issuerWorker);
        if (proof is null) return null;
        var fingerprint=Fingerprint(tenant,installation,issuer,subject,proof);
        var existing=await ReadAsync(connection,transaction,tenant,installation,work,token,issuer,subject,ct);
        CredentialIntent intent;
        if (existing is not null)
        {
            if (existing.ApprovalRevision!=proof.ApprovalRevision || existing.Fingerprint!=fingerprint)
                throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",correlation,new InvalidDataException());
            intent=existing;
        }
        else
        {
            intent=new(Guid.NewGuid(),Guid.NewGuid(),proof.ApprovalRevision,fingerprint,"prepared",null,correlation);
            await using var create=new NpgsqlCommand("SELECT platform.create_installation_credential_intent(@tenant,@installation,@work,@token,@issuer,@subject,@operation,@generation,@fingerprint,@correlation)",connection,transaction);
            create.Parameters.AddWithValue("tenant",tenant); create.Parameters.AddWithValue("installation",installation); create.Parameters.AddWithValue("work",work);
            create.Parameters.AddWithValue("token",token); create.Parameters.AddWithValue("issuer",issuer); create.Parameters.AddWithValue("subject",subject);
            create.Parameters.AddWithValue("operation",intent.OperationId); create.Parameters.AddWithValue("generation",intent.GenerationId);
            create.Parameters.AddWithValue("fingerprint",fingerprint); create.Parameters.AddWithValue("correlation",correlation);
            if (await create.ExecuteScalarAsync(ct) is not true)
            {
                if (providerPin is not null) return null;
                throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",correlation,new InvalidOperationException());
            }
        }
        try { await transaction.CommitAsync(ct); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",correlation,error); }
        return intent;
    }

    internal static async Task<bool> BeginWriteAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,
        string issuer,string subject,CredentialIntent expected,CancellationToken ct,bool issuerWorker=false,string? providerPin=null)
    {
        if (expected is null || expected.CorrelationId==Guid.Empty) throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",Guid.NewGuid(),new ArgumentException());
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await SetProviderPinAsync(connection,transaction,"challenge",providerPin,ct);
        var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct,issuerWorker);
        if (proof is null) return false;
        var existing=await ReadAsync(connection,transaction,tenant,installation,work,token,issuer,subject,ct);
        if (existing is null || existing.OperationId!=expected.OperationId || existing.GenerationId!=expected.GenerationId ||
            existing.ApprovalRevision!=proof.ApprovalRevision || existing.Fingerprint!=Fingerprint(tenant,installation,issuer,subject,proof) ||
            existing.Fingerprint!=expected.Fingerprint) return false;
        if (existing.State!="prepared") return false;
        await using (var begin=new NpgsqlCommand("SELECT platform.begin_installation_credential_write(@tenant,@operation,@token)",connection,transaction))
        {
            begin.Parameters.AddWithValue("tenant",tenant); begin.Parameters.AddWithValue("operation",expected.OperationId); begin.Parameters.AddWithValue("token",token);
            if (await begin.ExecuteScalarAsync(ct) is not true) return false;
        }
        try { await transaction.CommitAsync(ct); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",expected.CorrelationId,error); }
        return true;
    }

    // Caller must already have read and verified the exact provider version.
    // This records that evidence only; it does not authorize delivery or activation.
    internal static async Task<bool> MarkStoredAfterVerificationAsync(NpgsqlConnection connection,Guid tenant,Guid installation,Guid work,long token,
        string issuer,string subject,CredentialIntent expected,CancellationToken ct,bool issuerWorker=false,string? providerPin=null)
    {
        if (expected is null || expected.CorrelationId==Guid.Empty) throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",Guid.NewGuid(),new ArgumentException());
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await SetProviderPinAsync(connection,transaction,"challenge",providerPin,ct);
        var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct,issuerWorker);
        if (proof is null) return false;
        var existing=await ReadAsync(connection,transaction,tenant,installation,work,token,issuer,subject,ct);
        if (existing is null || existing.OperationId!=expected.OperationId || existing.GenerationId!=expected.GenerationId ||
            existing.ApprovalRevision!=proof.ApprovalRevision || existing.Fingerprint!=Fingerprint(tenant,installation,issuer,subject,proof) ||
            existing.Fingerprint!=expected.Fingerprint) return false;
        if (existing.State=="stored") return existing.VaultVersion==1;
        if (existing.State!="writing") return false;
        await using (var finish=new NpgsqlCommand("SELECT platform.finish_installation_credential_write(@tenant,@operation,@token,1)",connection,transaction))
        {
            finish.Parameters.AddWithValue("tenant",tenant); finish.Parameters.AddWithValue("operation",expected.OperationId); finish.Parameters.AddWithValue("token",token);
            if (await finish.ExecuteScalarAsync(ct) is not true) return false;
        }
        try { await transaction.CommitAsync(ct); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",expected.CorrelationId,error); }
        return true;
    }

    internal static async Task<CredentialIntent?> ReadAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,Guid tenant,Guid installation,Guid work,long token,
        string issuer,string subject,CancellationToken ct)
    {
        await using (var read=new NpgsqlCommand("SELECT * FROM platform.get_installation_credential_intent(@tenant,@installation,@work,@token,@issuer,@subject)",connection,transaction))
        {
            read.Parameters.AddWithValue("tenant",tenant); read.Parameters.AddWithValue("installation",installation); read.Parameters.AddWithValue("work",work);
            read.Parameters.AddWithValue("token",token); read.Parameters.AddWithValue("issuer",issuer); read.Parameters.AddWithValue("subject",subject);
            await using var reader=await read.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) return new(reader.GetGuid(0),reader.GetGuid(1),reader.GetInt64(2),reader.GetString(3),reader.GetString(4),reader.IsDBNull(5) ? null : reader.GetInt64(5),reader.GetGuid(6));
            return null;
        }
    }

    internal static async Task SetProviderPinAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,string purpose,string? pin,CancellationToken ct)
    {
        if (pin is null) return;
        await using var command=new NpgsqlCommand("SELECT set_config($1,$2,true)",connection,transaction);
        command.Parameters.AddWithValue(purpose=="challenge" ? "crm.challenge_vault_pin" : "crm.issuer_vault_pin");
        command.Parameters.AddWithValue(pin);
        await command.ExecuteNonQueryAsync(ct);
    }

    internal static string Fingerprint(Guid tenant,Guid installation,string issuer,string subject,VerifiedInstallationActivationProof proof)
    {
        var projection=InstallationManifestProjection.Create(proof.Proof.Manifest);
        using var stream=new MemoryStream();
        using (var writer=new BinaryWriter(stream,Encoding.UTF8,leaveOpen:true))
        {
            writer.Write("crm-challenge-intent-v1"); writer.Write(tenant.ToString("D")); writer.Write(installation.ToString("D"));
            writer.Write(issuer); writer.Write(subject); writer.Write(proof.ApprovalRevision); writer.Write(projection.ModuleId); writer.Write(projection.ManifestHash);
            writer.Write($"/modules/{projection.ModuleId}/installations/{installation:D}");
            WriteSet(writer,proof.Proof.Schemas.Select(schema => schema.Reference.Sha256));
            WriteSet(writer,proof.GrantedScopes); WriteSet(writer,proof.ApprovedOrigins);
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }
    private static void WriteSet(BinaryWriter writer,IEnumerable<string> values)
    {
        var ordered=values.OrderBy(value => value,StringComparer.Ordinal).ToArray();
        writer.Write(ordered.Length); foreach (var value in ordered) writer.Write(value);
    }
}
