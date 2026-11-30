using Npgsql;

namespace Platform.Infrastructure.Persistence;

public enum MembershipCancellationStatus { Unverified, ReceiptExists, WitnessConfirmed, Cancelled }

// Operator recovery only on the original isolated primary. A missing receipt alone is never terminal evidence.
public static class MembershipRevokeCancellation
{
    private sealed record Claim(byte[] Operation,byte[] Prior,byte[] Origin,string Terminal,byte[]? After);

    public static async Task<MembershipCancellationStatus> CancelAsync(string crm,string witness,Guid stream,Guid tenant,Guid claim,CancellationToken ct)
    {
        if (stream==Guid.Empty || tenant==Guid.Empty || claim==Guid.Empty) return MembershipCancellationStatus.Unverified;
        async Task<Claim?> Observe(NpgsqlConnection connection)
        {
            await using var command=new NpgsqlCommand("SELECT * FROM membership_witness.cancellation_claim($1,$2,$3)",connection);
            Bind(command,stream,tenant,claim);
            await using var rows=await command.ExecuteReaderAsync(ct);
            return await rows.ReadAsync(ct) ? new(rows.GetFieldValue<byte[]>(0),rows.GetFieldValue<byte[]>(1),rows.GetFieldValue<byte[]>(2),
                rows.GetString(3),rows.IsDBNull(4)?null:rows.GetFieldValue<byte[]>(4)) : null;
        }

        async Task<object?> Commit(NpgsqlConnection connection,string sql,params object[] values)
        {
            await using var tx=await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted,ct);
            await using var command=new NpgsqlCommand(sql,connection,tx);
            Bind(command,values);
            var outcome=await command.ExecuteScalarAsync(ct);
            await tx.CommitAsync(ct);
            return outcome;
        }

        async Task<byte[]?> ReadFence(Claim evidence)
        {
            await using var reader=new NpgsqlConnection(crm);
            await reader.OpenAsync(ct);
            await using var query=new NpgsqlCommand("SELECT membership_cutover.fenced_revoke_digest($1,$2,$3,$4,$5)",reader);
            Bind(query,tenant,evidence.Operation,claim,evidence.Prior,evidence.Origin);
            return await query.ExecuteScalarAsync(ct) as byte[];
        }

        try
        {
            await using var remote=new NpgsqlConnection(witness);
            await remote.OpenAsync(ct);
            var evidence=await Observe(remote);
            if (evidence is null) return MembershipCancellationStatus.Unverified;
            if (evidence.Terminal=="applied") return MembershipCancellationStatus.WitnessConfirmed;
            if (evidence.Terminal=="pending")
            {
                await using var local=new NpgsqlConnection(crm);
                await local.OpenAsync(ct);
                var result=await Commit(local,"SELECT membership_cutover.fence_revoke($1,$2,$3,$4,$5)",
                    tenant,evidence.Operation,claim,evidence.Prior,evidence.Origin);
                if (result is "receipt_exists") return MembershipCancellationStatus.ReceiptExists;
                if (result is not "fenced") return MembershipCancellationStatus.Unverified;
            }
            var after=await ReadFence(evidence);
            if (after is null) return MembershipCancellationStatus.Unverified;
            if (evidence.Terminal=="pending")
                await Commit(remote,"SELECT membership_witness.cancel_revoke($1,$2,$3,$4,$5,$6,$7)",
                    stream,tenant,claim,evidence.Operation,evidence.Prior,evidence.Origin,after);
            await using var verifier=new NpgsqlConnection(witness);
            await verifier.OpenAsync(ct);
            var terminal=await Observe(verifier);
            if (terminal is not {Terminal:"cancelled",After:not null} || !after.AsSpan().SequenceEqual(terminal.After))
                return MembershipCancellationStatus.Unverified;
            var current=await ReadFence(evidence);
            return current is not null && current.AsSpan().SequenceEqual(after)
                ? MembershipCancellationStatus.Cancelled : MembershipCancellationStatus.Unverified;
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException) { return MembershipCancellationStatus.Unverified; }
    }

    private static void Bind(NpgsqlCommand command,params object[] values)
    {
        foreach(var value in values) command.Parameters.Add(new NpgsqlParameter{Value=value});
    }
}
