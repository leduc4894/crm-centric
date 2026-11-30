using System.Data;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Npgsql;

namespace Platform.Infrastructure.Integration;

internal sealed record ReceiverTrustWitnessResult(bool Success, string Reason, Guid CorrelationId);

// Invoked by the explicit witnessed operator command. A point-in-time comparison cannot reopen the gate.
// The coordinator alone holds both credentials. A CRM owner can still write outside it.
internal static class ReceiverTrustWitness
{
    private sealed class DurabilityUnverifiedException : Exception;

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
            await using var profile=new NpgsqlCommand("SELECT trust_witness_guard.stream_matches($1)",crm);
            profile.Parameters.AddWithValue(stream);
            if (await profile.ExecuteScalarAsync(ct) is not true) return new(false,"RECEIVER_TRUST_WITNESS_PROFILE_INVALID",operation);
            var state = await RecordAsync(witness, stream, claim, 1, ct);
            if (state == 0) return new(false, "RECEIVER_TRUST_WITNESS_CLAIM_CONFLICT", operation);
            if (state == 3)
                return await RejectedAsync(crm, witness, stream, claim, ct);
            if (state == 2) return await MatchesAsync(crm, witness, stream, ct, operation);
            if (!await CompareAsync(crm, witness, stream, claim, allowMissingTail:true, ct))
                return new(false, "RECEIVER_TRUST_WITNESS_HISTORY_DIVERGED", operation);
            // A previous lost COMMIT reply may already have applied this revision.
            var applied = await ApplyAsync(crm, stream, claim, bytes, ct);
            if (applied == 3)
            {
                if (!await HasFenceAsync(crm,stream,claim,ct) || await RecordAsync(witness,stream,claim,3,ct) != 3)
                    return new(false,"RECEIVER_TRUST_WITNESS_HISTORY_DIVERGED",operation);
                return await RejectedAsync(crm,witness,stream,claim,ct);
            }
            if (applied != 1) return new(false,"RECEIVER_TRUST_WITNESS_HISTORY_DIVERGED",operation);
            if (!await CompareAsync(crm, witness, stream, claim, allowMissingTail:false, ct))
                return new(false, "RECEIVER_TRUST_WITNESS_HISTORY_DIVERGED", operation);
            if (await RecordAsync(witness, stream, claim, 2, ct) != 2)
                return new(false, "RECEIVER_TRUST_WITNESS_CLAIM_CONFLICT", operation);
            return await MatchesAsync(crm, witness, stream, ct, operation);
        }
        catch (DurabilityUnverifiedException) { return new(false,"RECEIVER_TRUST_WITNESS_DURABILITY_UNVERIFIED",operation); }
        catch (InvalidDataException) { return new(false, "RECEIVER_TRUST_WITNESS_INPUT_INVALID", operation); }
        catch (BootstrapProcessingException) { throw; }
        catch (Exception error) when (error is NpgsqlException or IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            throw new BootstrapProcessingException("RECEIVER_TRUST_WITNESS_UNKNOWN", operation, error);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task<int> ApplyAsync(NpgsqlConnection crm, Guid stream, Claim claim, byte[] bytes, CancellationToken ct)
    {
        await using var tx = await crm.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await using var command = new NpgsqlCommand("SELECT trust_witness_local.apply(@stream,@rev,@op,@snapshot)",crm,tx);
        command.Parameters.AddWithValue("stream",stream);
        command.Parameters.AddWithValue("rev",claim.Revision);
        command.Parameters.AddWithValue("op",claim.Operation);
        command.Parameters.AddWithValue("snapshot",bytes);
        var applied = (int)(await command.ExecuteScalarAsync(ct))!;
        await tx.CommitAsync(ct);
        return applied;
    }

    private static async Task<bool> HasFenceAsync(NpgsqlConnection crm, Guid stream, Claim claim, CancellationToken ct)
    {
        await using var observation=await crm.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT FROM trust_witness_local.rejections
              WHERE stream=@stream AND revision=@rev AND operation=@op AND digest=@digest)
            """,crm,observation);
        command.Parameters.AddWithValue("stream",stream);
        command.Parameters.AddWithValue("rev",claim.Revision);
        command.Parameters.AddWithValue("op",claim.Operation);
        command.Parameters.AddWithValue("digest",claim.Digest);
        if (await command.ExecuteScalarAsync(ct) is not true) return false;
        await RequireDurableReadbackAsync(crm,observation,ct);
        return true;
    }

    private static async Task<ReceiverTrustWitnessResult> RejectedAsync(NpgsqlConnection crm,NpgsqlConnection witness,
        Guid stream,Claim claim,CancellationToken ct)
    {
        var matches = await HasFenceAsync(crm,stream,claim,ct) && (await MatchesAsync(crm,witness,stream,ct,claim.Operation)).Success;
        return new(false,matches ? "RECEIVER_TRUST_WITNESS_POLICY_REJECTED" : "RECEIVER_TRUST_WITNESS_HISTORY_DIVERGED",claim.Operation);
    }

    private static async Task<int> RecordAsync(NpgsqlConnection witness, Guid stream, Claim claim, int action, CancellationToken ct)
    {
        await using var tx = await witness.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var command = new NpgsqlCommand("SELECT trust_witness.record(@stream,@rev,@op,@digest,@action)", witness, tx);
        command.Parameters.AddWithValue("stream", stream);
        command.Parameters.AddWithValue("rev", claim.Revision);
        command.Parameters.AddWithValue("op", claim.Operation);
        command.Parameters.AddWithValue("digest", claim.Digest);
        command.Parameters.AddWithValue("action", action);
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
        catch (DurabilityUnverifiedException) { return new(false,"RECEIVER_TRUST_WITNESS_DURABILITY_UNVERIFIED",correlation); }
        catch (Exception error) when (error is NpgsqlException or IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            throw new BootstrapProcessingException("RECEIVER_TRUST_WITNESS_UNKNOWN", correlation, error);
        }
    }

    private static async Task<bool> CompareAsync(NpgsqlConnection crm, NpgsqlConnection witness, Guid stream,
        Claim? pending, bool allowMissingTail, CancellationToken ct)
    {
        const string localSql = """
            SELECT 0,0::bigint,NULL::uuid,NULL::bytea,EXISTS(
                SELECT FROM platform.integration_receiver_trust_head h
                LEFT JOIN LATERAL (SELECT * FROM platform.integration_receiver_trust_history ORDER BY revision DESC LIMIT 1) last ON true
                WHERE h.singleton AND trust_witness_guard.stream_matches(@stream) AND trust_witness_local.ownership_matches() AND h.revision=coalesce(last.revision,0)
                  AND h.snapshot IS NOT DISTINCT FROM last.snapshot AND h.content_hash IS NOT DISTINCT FROM last.content_hash)
            UNION ALL SELECT 1,revision,correlation_id,content_hash,content_hash=sha256(snapshot)
                FROM platform.integration_receiver_trust_history
            UNION ALL SELECT 2,revision,operation,digest,true FROM trust_witness_local.rejections WHERE stream=@stream
            ORDER BY 1,2,3
            """;
        const string externalSql = """
            SELECT 0,0::bigint,NULL::uuid,NULL::bytea,EXISTS(SELECT FROM trust_witness.stream WHERE id=@stream)
            UNION ALL SELECT CASE WHEN r.operation IS NULL THEN 1 ELSE 2 END,c.revision,c.operation,c.digest,
                r.operation IS NOT NULL OR f.operation IS NOT NULL
                FROM trust_witness.claims c LEFT JOIN trust_witness.confirmations f USING(revision,operation)
                LEFT JOIN trust_witness.rejections r USING(operation)
            ORDER BY 1,2,3
            """;
        // Finish each statement and dispose its reader before contacting the other database.
        var external = await SummarizeAsync(witness,externalSql,stream,pending,true,ct);
        var local = await SummarizeAsync(crm,localSql,stream,pending,false,ct);
        if (external is null || local is null || !external.Rejections.SequenceEqual(local.Rejections)) return false;
        if (external.Count==0) return false;
        if (local.Count==external.Count) return local.History.SequenceEqual(external.History);
        return allowMissingTail && local.Count==external.Count-1 && external.BeforePending is not null
            && local.History.SequenceEqual(external.BeforePending);
    }

    private sealed record Summary(long Count,byte[] History,byte[] Rejections,byte[]? BeforePending);

    private static async Task<Summary?> SummarizeAsync(NpgsqlConnection connection,string sql,Guid stream,
        Claim? pending,bool external,CancellationToken ct)
    {
        // Begin on this connection so a caller's open transaction or historical snapshot cannot be certified.
        await using var observation=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        var summary=await ReadSummaryAsync(connection,observation,sql,stream,pending,external,ct);
        if (summary is not null) await RequireDurableReadbackAsync(connection,observation,ct);
        return summary;
    }

    private static async Task RequireDurableReadbackAsync(NpgsqlConnection connection,NpgsqlTransaction observation,CancellationToken ct)
    {
        const string safe="current_setting('fsync')='on' AND current_setting('full_page_writes')='on' AND current_setting('transaction_read_only')='off' AND NOT pg_is_in_recovery()";
        // Sample after consuming the committed rows. Even an asynchronous commit observed above precedes this position.
        await using var sample=new NpgsqlCommand($"SELECT CASE WHEN {safe} THEN pg_current_wal_insert_lsn()::text END",connection,observation);
        if (await sample.ExecuteScalarAsync(ct) is not string position) throw new DurabilityUnverifiedException();
        // Emit a fixed, nontransactional flush marker only for an unflushed tail (also on an otherwise idle cluster).
        await using var flush=new NpgsqlCommand("SELECT pg_logical_emit_message(false,'crm_trust_readback',''::text,true) WHERE pg_current_wal_flush_lsn()<$1::pg_lsn",connection,observation);
        flush.Parameters.AddWithValue(position);
        await flush.ExecuteNonQueryAsync(ct);
        await using var confirmed=new NpgsqlCommand($"SELECT {safe} AND pg_current_wal_flush_lsn()>=$1::pg_lsn",connection,observation);
        confirmed.Parameters.AddWithValue(position);
        if (await confirmed.ExecuteScalarAsync(ct) is not true) throw new DurabilityUnverifiedException();
    }

    private static async Task<Summary?> ReadSummaryAsync(NpgsqlConnection connection,NpgsqlTransaction observation,string sql,Guid stream,
        Claim? pending,bool external,CancellationToken ct)
    {
        await using var command=new NpgsqlCommand(sql,connection,observation);
        command.Parameters.AddWithValue("stream",stream);
        await using var reader=await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || !reader.GetBoolean(4)) return null;
        using var history=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var rejected=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var tuple=new byte[56]; // big-endian revision, 16 UUID bytes, 32 digest bytes.
        long count=0; byte[]? beforePending=null;
        while (await reader.ReadAsync(ct))
        {
            var kind=reader.GetInt32(0);
            var revision=reader.GetInt64(1);
            var op=reader.GetGuid(2);
            var digest=reader.GetFieldValue<byte[]>(3);
            if (digest.Length!=32) return null;
            var own=pending?.Revision==revision && pending.Operation==op && pending.Digest.SequenceEqual(digest);
            if (kind==1)
            {
                if (beforePending is not null || ++count!=revision) return null;
                if (!reader.GetBoolean(4))
                {
                    if (!external || !own) return null;
                    beforePending=history.GetCurrentHash();
                }
            }
            // The pending operation's committed local rejection is published separately.
            else if (!external && own) continue;
            BinaryPrimitives.WriteInt64BigEndian(tuple,revision);
            op.TryWriteBytes(tuple.AsSpan(8,16));
            digest.CopyTo(tuple,24);
            (kind==1 ? history : rejected).AppendData(tuple);
        }
        return new(count,history.GetHashAndReset(),rejected.GetHashAndReset(),beforePending);
    }
}
