using Npgsql;

namespace Platform.Infrastructure.Persistence;

public static class MembershipBaseline
{
    public static async Task<bool> CheckAsync(string crm, string witness, Guid tenant, Guid stream,
        bool enroll, CancellationToken cancellationToken)
    {
        if (tenant == Guid.Empty || stream == Guid.Empty) return false;
        var digest = await ReadFrozenAsync(crm, tenant, cancellationToken);
        if (digest is null) return false;
        if (enroll)
        {
            await using var connection = new NpgsqlConnection(witness);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var durable = new NpgsqlCommand("SET LOCAL synchronous_commit=on", connection, transaction);
            await durable.ExecuteNonQueryAsync(cancellationToken);
            await using var write = WitnessCommand("enroll", connection, stream, tenant, digest);
            write.Transaction = transaction;
            await write.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await using (var connection = new NpgsqlConnection(witness))
        {
            await connection.OpenAsync(cancellationToken);
            await using var read = WitnessCommand("matches", connection, stream, tenant, digest);
            if (await read.ExecuteScalarAsync(cancellationToken) is not true) return false;
        }
        var confirmed = await ReadFrozenAsync(crm, tenant, cancellationToken);
        return confirmed is not null && digest.AsSpan().SequenceEqual(confirmed);
    }

    private static NpgsqlCommand WitnessCommand(string function, NpgsqlConnection connection,
        Guid stream, Guid tenant, byte[] digest)
    {
        var command = new NpgsqlCommand($"SELECT membership_witness.{function}(@stream,@tenant,@digest)", connection);
        command.Parameters.AddWithValue("stream", stream);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("digest", digest);
        return command;
    }

    private static async Task<byte[]?> ReadFrozenAsync(string crm, Guid tenant, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(crm);
        await connection.OpenAsync(ct);
        await using var read = new NpgsqlCommand("SELECT membership_cutover.digest(@tenant)", connection);
        read.Parameters.AddWithValue("tenant", tenant);
        return await read.ExecuteScalarAsync(ct) as byte[];
    }
}
