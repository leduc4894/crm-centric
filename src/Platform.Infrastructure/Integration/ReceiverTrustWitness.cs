using System.Data;
using System.Security.Cryptography;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record ReceiverTrustWitnessResult(bool Success, string Reason, Guid CorrelationId);

// Unregistered. A point-in-time comparison of one policy stream cannot reopen the gate.
// The coordinator alone holds both credentials. A CRM owner can still write outside it.
internal static class ReceiverTrustWitness
{
    private sealed record Claim(long Revision, Guid Operation, byte[] Digest);

    internal static async Task<ReceiverTrustWitnessResult> PublishAsync(NpgsqlConnection crm, NpgsqlConnection witness, Guid stream,
        long expected, Guid operation, ReadOnlyMemory<byte> snapshot, CancellationToken ct)
    {
        if (stream == Guid.Empty || operation == Guid.Empty || expected is < 0 or long.MaxValue || snapshot.Length is < 1 or > 262144)
            return new(false, "RECEIVER_TRUST_WITNESS_INPUT_INVALID", operation == Guid.Empty ? Guid.NewGuid() : operation);
        var bytes = snapshot.ToArray();
        try
        {
            _ = IntegrationReceiverTrustParser.Parse(bytes);
            var claim = new Claim(expected + 1, operation, SHA256.HashData(bytes));
            var state = await RecordAsync(witness, stream, claim, false, ct);
            if (state == 0) return new(false, "RECEIVER_TRUST_WITNESS_CLAIM_CONFLICT", operation);
            if (state == 2) return await MatchesAsync(crm, witness, stream, ct, operation);
            if (!await CompareAsync(crm, witness, stream, claim, allowMissingTail:true, ct))
                return new(false, "RECEIVER_TRUST_WITNESS_HISTORY_DIVERGED", operation);
            // A previous lost COMMIT reply may already have applied this revision.
            await IntegrationReceiverTrustStore.ReplaceAsync(crm, bytes, expected, operation, ct);
            if (!await CompareAsync(crm, witness, stream, claim, allowMissingTail:false, ct))
                return new(false, "RECEIVER_TRUST_WITNESS_HISTORY_DIVERGED", operation);
            if (await RecordAsync(witness, stream, claim, true, ct) != 2)
                return new(false, "RECEIVER_TRUST_WITNESS_CLAIM_CONFLICT", operation);
            return await MatchesAsync(crm, witness, stream, ct, operation);
        }
        catch (InvalidDataException) { return new(false, "RECEIVER_TRUST_WITNESS_INPUT_INVALID", operation); }
        catch (BootstrapProcessingException) { throw; }
        catch (Exception error) when (error is NpgsqlException or IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            throw new BootstrapProcessingException("RECEIVER_TRUST_WITNESS_UNKNOWN", operation, error);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task<int> RecordAsync(NpgsqlConnection witness, Guid stream, Claim claim, bool confirm, CancellationToken ct)
    {
        await using var tx = await witness.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var command = new NpgsqlCommand("SELECT trust_witness.record(@stream,@rev,@op,@digest,@confirm)", witness, tx);
        command.Parameters.AddWithValue("stream", stream);
        command.Parameters.AddWithValue("rev", claim.Revision);
        command.Parameters.AddWithValue("op", claim.Operation);
        command.Parameters.AddWithValue("digest", claim.Digest);
        command.Parameters.AddWithValue("confirm", confirm);
        var result = (int)(await command.ExecuteScalarAsync(ct))!;
        await tx.CommitAsync(ct);
        return result;
    }

    internal static async Task<ReceiverTrustWitnessResult> MatchesAsync(NpgsqlConnection crm, NpgsqlConnection witness, Guid stream,
        CancellationToken ct, Guid? operation = null)
    {
        var correlation = operation ?? Guid.NewGuid();
        try
        {
            var exact = await CompareAsync(crm, witness, stream, null, false, ct);
            return new(exact, exact ? "RECEIVER_TRUST_HISTORY_MATCHED" : "RECEIVER_TRUST_WITNESS_HISTORY_DIVERGED", correlation);
        }
        catch (Exception error) when (error is NpgsqlException or IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            throw new BootstrapProcessingException("RECEIVER_TRUST_WITNESS_UNKNOWN", correlation, error);
        }
    }

    private static async Task<bool> CompareAsync(NpgsqlConnection crm, NpgsqlConnection witness, Guid stream,
        Claim? pending, bool allowMissingTail, CancellationToken ct)
    {
        // Each single statement observes its own consistent PostgreSQL snapshot. Revision zero
        // authenticates the expected witness stream and verifies the CRM head/history linkage.
        const string localSql = """
            SELECT 0::bigint, NULL::uuid, NULL::bytea, EXISTS(
                SELECT FROM platform.integration_receiver_trust_head h
                LEFT JOIN LATERAL (SELECT * FROM platform.integration_receiver_trust_history ORDER BY revision DESC LIMIT 1) last ON true
                WHERE h.singleton AND h.revision=coalesce(last.revision,0)
                  AND h.snapshot IS NOT DISTINCT FROM last.snapshot AND h.content_hash IS NOT DISTINCT FROM last.content_hash)
            UNION ALL SELECT revision,correlation_id,content_hash,content_hash=sha256(snapshot)
                FROM platform.integration_receiver_trust_history ORDER BY 1
            """;
        const string externalSql = """
            SELECT 0::bigint, NULL::uuid, NULL::bytea, EXISTS(SELECT FROM trust_witness.stream WHERE id=@stream)
            UNION ALL SELECT c.revision,c.operation,c.digest,f.revision IS NOT NULL
                FROM trust_witness.claims c LEFT JOIN trust_witness.confirmations f USING(revision) ORDER BY 1
            """;
        await using var local = new NpgsqlCommand(localSql, crm);
        await using var external = new NpgsqlCommand(externalSql, witness);
        external.Parameters.AddWithValue("stream", stream);
        await using var wr = await external.ExecuteReaderAsync(ct);
        await using var db = await local.ExecuteReaderAsync(ct);
        if (!await wr.ReadAsync(ct) || !wr.GetBoolean(3) || !await db.ReadAsync(ct) || !db.GetBoolean(3)) return false;
        long sequence = 0;
        while (await wr.ReadAsync(ct))
        {
            sequence++;
            var revision = wr.GetInt64(0);
            var operation = wr.GetGuid(1);
            var digest = wr.GetFieldValue<byte[]>(2);
            if (sequence != revision || digest.Length != 32) return false;
            var isPending = !wr.GetBoolean(3);
            if (isPending && (pending is null || pending.Revision != revision || pending.Operation != operation
                || !CryptographicOperations.FixedTimeEquals(pending.Digest, digest))) return false;
            if (!await db.ReadAsync(ct))
                return isPending && allowMissingTail && !await wr.ReadAsync(ct);
            if (db.GetInt64(0) != revision || db.GetGuid(1) != operation || !db.GetBoolean(3)
                || !CryptographicOperations.FixedTimeEquals(digest, db.GetFieldValue<byte[]>(2))) return false;
        }
        return sequence > 0 && !await db.ReadAsync(ct);
    }
}
