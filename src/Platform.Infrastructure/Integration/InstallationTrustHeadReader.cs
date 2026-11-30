using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// The caller must retain this transaction through its guarded DB effect.
// A valid publisher snapshot alone never grants consent or outbound access.
internal static class InstallationTrustHeadReader
{
    internal static async Task<PublisherTrustSnapshot> ReadLockedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct,bool gate=false,bool issuerWorker=false)
    {
        if (transaction.Connection != connection || transaction.IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        if (gate && issuerWorker) throw new InvalidOperationException("INSTALL_TRUST_TRANSACTION_INVALID");
        await using var command = new NpgsqlCommand(gate ? "SELECT revision,snapshot FROM platform.gate_lock_installation_trust()" : issuerWorker ? "SELECT revision,snapshot FROM platform.issuer_lock_installation_trust()" : "SELECT revision,snapshot FROM platform.lock_installation_trust()", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("INSTALL_TRUST_UNAVAILABLE");
        var revision = reader.GetInt64(0);
        var snapshot = reader.GetFieldValue<byte[]>(1);
        return InstallationTrustSnapshotParser.Parse(revision, snapshot);
    }
}
