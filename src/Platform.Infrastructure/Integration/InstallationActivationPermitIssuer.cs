using System.Data;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record InstallationActivationPermit(Guid Id,Uri Target,string Kind);

// Ungranted internal issuance only. The returned permit is not authorization to
// open a socket until a separate connector consumes and commits it, verifies all
// DNS answers and pins the connection within the remaining permit lifetime.
internal static class InstallationActivationPermitIssuer
{
    internal static async Task<InstallationActivationPermit?> IssueAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        Guid tenant,Guid installation,Guid work,long token,string issuer,string subject,string kind,Guid correlation,byte[] nonceHash,CancellationToken ct)
    {
        if (transaction.Connection!=connection || transaction.IsolationLevel!=IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        if (correlation==Guid.Empty || nonceHash is not { Length:32 }) return null;
        var proof=await InstallationActivationProofReader.ReadAsync(connection,transaction,tenant,installation,issuer,subject,ct);
        if (proof is null) return null;
        var intent=await InstallationCredentialIntentStore.ReadAsync(connection,transaction,tenant,installation,work,token,issuer,subject,ct);
        if (intent is null || intent.State!="stored" || intent.VaultVersion!=1 || intent.ApprovalRevision!=proof.ApprovalRevision ||
            intent.Fingerprint!=InstallationCredentialIntentStore.Fingerprint(tenant,installation,issuer,subject,proof)) return null;
        var target=InstallationActivationTarget.SelectAuthorized(proof.Proof.Manifest,kind,proof.ApprovedOrigins,proof.Proof.AllowedOrigins);
        var origin=InstallationManifestProjection.Origin(target);
        await using var command=new NpgsqlCommand("SELECT platform.issue_installation_activation_permit(@tenant,@installation,@work,@token,@issuer,@subject,@kind,@origin,@target,@manifest,@trust,@approval,@generation,@correlation,@nonce)",connection,transaction);
        command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("installation",installation); command.Parameters.AddWithValue("work",work); command.Parameters.AddWithValue("token",token);
        command.Parameters.AddWithValue("issuer",issuer); command.Parameters.AddWithValue("subject",subject); command.Parameters.AddWithValue("kind",kind); command.Parameters.AddWithValue("origin",origin);
        command.Parameters.AddWithValue("target",SHA256.HashData(Encoding.UTF8.GetBytes(target.OriginalString))); command.Parameters.AddWithValue("manifest",proof.Proof.Manifest.Publisher.ManifestHash);
        command.Parameters.AddWithValue("trust",proof.Proof.Manifest.Publisher.TrustRevision); command.Parameters.AddWithValue("approval",proof.ApprovalRevision); command.Parameters.AddWithValue("generation",intent.GenerationId);
        command.Parameters.AddWithValue("correlation",correlation); command.Parameters.AddWithValue("nonce",nonceHash);
        return await command.ExecuteScalarAsync(ct) is Guid id ? new(id,target,kind) : null;
    }
}
