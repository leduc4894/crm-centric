using System.Data;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Unregistered trusted composition. A permit is bookkeeping only until a
// separate connector consumes it, validates DNS and pins the socket.
internal static class InstallationSchemaPermitIssuer
{
    internal static async Task<Guid?> IssueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid tenant, Guid work, long token, string destination, Guid correlation, byte[] nonceHash, CancellationToken ct)
    {
        if (transaction.Connection != connection || transaction.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        var candidate = await InstallationSchemaCandidateReader.ReadAsync(connection,transaction,tenant,work,token,ct);
        if (candidate is null) return null;
        var target = InstallationSchemaTarget.Select(candidate,destination);
        var origin = InstallationManifestProjection.Origin(target);
        await using var command = new NpgsqlCommand("SELECT platform.issue_installation_schema_permit(@tenant,@work,@token,@origin,@target,@manifest,@trust,@correlation,@nonce)",connection,transaction);
        command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("work",work); command.Parameters.AddWithValue("token",token);
        command.Parameters.AddWithValue("origin",origin); command.Parameters.AddWithValue("target",SHA256.HashData(Encoding.UTF8.GetBytes(destination)));
        command.Parameters.AddWithValue("manifest",candidate.Publisher.ManifestHash); command.Parameters.AddWithValue("trust",candidate.Publisher.TrustRevision);
        command.Parameters.AddWithValue("correlation",correlation); command.Parameters.AddWithValue("nonce",nonceHash);
        return await command.ExecuteScalarAsync(ct) is Guid permit ? permit : null;
    }
}
