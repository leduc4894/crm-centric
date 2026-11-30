using System.Data;
using System.Security.Cryptography;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record VersionedIntegrationReceiverTrust(long Revision,IntegrationReceiverTrustSnapshot Snapshot)
{ public override string ToString() => nameof(VersionedIntegrationReceiverTrust); }

// Operator path and final locked read are deliberately unregistered. Candidate
// lookup must release its lock before tenant locks; final authorization rereads
// this head under the same transaction as its tenant/snapshot checks and allow.
internal static class IntegrationReceiverTrustStore
{
    internal static async Task<long?> ReplaceAsync(NpgsqlConnection connection,ReadOnlyMemory<byte> bytes,long expected,Guid correlation,CancellationToken ct)
    {
        var copy=bytes.ToArray();
        try
        {
            _=IntegrationReceiverTrustParser.Parse(copy);
            if (expected<0 || correlation==Guid.Empty) throw new InvalidOperationException("INTEGRATION_RECEIVER_TRUST_INVALID");
            await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await ReceiverTrustCutover.RequireLocalWriteAllowedAsync(connection,transaction,ct);
            await using var command=new NpgsqlCommand("SELECT platform.replace_integration_receiver_trust(@snapshot,@expected,@correlation)",connection,transaction);
            command.Parameters.AddWithValue("snapshot",copy); command.Parameters.AddWithValue("expected",expected); command.Parameters.AddWithValue("correlation",correlation);
            object? result;
            try { result=await command.ExecuteScalarAsync(ct); }
            catch (PostgresException error) when (error.SqlState==PostgresErrorCodes.InsufficientPrivilege) { throw new InvalidOperationException("INTEGRATION_RECEIVER_TRUST_DENIED"); }
            if (result is not long revision) return null;
            try { await transaction.CommitAsync(ct); }
            catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",correlation,error); }
            return revision;
        }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }

    internal static async Task<VersionedIntegrationReceiverTrust?> ReadCandidateAsync(NpgsqlConnection connection,CancellationToken ct)
    {
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        var result=await ReadLockedAsync(connection,transaction,ct); await transaction.CommitAsync(ct); return result;
    }

    internal static async Task<VersionedIntegrationReceiverTrust?> ReadLockedAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,CancellationToken ct)
    {
        if (transaction.Connection!=connection || transaction.IsolationLevel!=IsolationLevel.ReadCommitted) throw new InvalidOperationException("INTEGRATION_RECEIVER_TRUST_TRANSACTION_INVALID");
        await using var command=new NpgsqlCommand("SELECT snapshot,revision,content_hash FROM platform.lock_integration_receiver_trust()",connection,transaction);
        await using var reader=await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var bytes=reader.GetFieldValue<byte[]>(0); var revision=reader.GetInt64(1); var hash=reader.GetFieldValue<byte[]>(2);
        try
        {
            if (revision<=0 || hash.Length!=32 || !CryptographicOperations.FixedTimeEquals(hash,SHA256.HashData(bytes))) throw new InvalidDataException("INTEGRATION_RECEIVER_TRUST_INVALID");
            return new(revision,IntegrationReceiverTrustParser.Parse(bytes));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); CryptographicOperations.ZeroMemory(hash); }
    }
}
