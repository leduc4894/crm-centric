using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Internal adapter only. Authenticated caller identity must be established by
// a trusted boundary, and the caller must commit before acknowledging approval.
internal static class InstallationApprovalStore
{
    internal static async Task<string> ApproveAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,Guid tenant,Guid installation,
        string issuer,string subject,long revision,string manifestHash,string[] schemaHashes,string[] scopes,string[] origins,Guid correlation,CancellationToken ct)
    {
        if (transaction.Connection!=connection || transaction.IsolationLevel!=IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        var proof=await InstallationApprovalProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct);
        if (proof is null) return "not_found";
        await using var command=new NpgsqlCommand("SELECT platform.store_installation_approval(@tenant,@installation,@issuer,@subject,@revision,@hash,@schemas,@scopes,@origins,@correlation,@trust)",connection,transaction);
        command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("installation",installation);
        command.Parameters.AddWithValue("issuer",issuer); command.Parameters.AddWithValue("subject",subject); command.Parameters.AddWithValue("revision",revision);
        command.Parameters.AddWithValue("hash",manifestHash); command.Parameters.AddWithValue("schemas",schemaHashes); command.Parameters.AddWithValue("scopes",scopes);
        command.Parameters.AddWithValue("origins",origins); command.Parameters.AddWithValue("correlation",correlation); command.Parameters.AddWithValue("trust",proof.Manifest.Publisher.TrustRevision);
        return (string)(await command.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("INSTALL_STORE_UNAVAILABLE"));
    }
}
