using Npgsql;

namespace Platform.Infrastructure.Integration;

internal static class ReceiverTrustCutover
{
    internal const string Required="RECEIVER_TRUST_WITNESS_REQUIRED";

    internal static async Task RequireLocalWriteAllowedAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,CancellationToken ct)
    {
        // Schema installation takes the same transaction lock. Read the catalog in a fresh
        // READ COMMITTED statement after waiting, and retain the lock through the legacy write.
        await using var gate=new NpgsqlCommand("SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('crm.receiver-trust.cutover',0))",connection,transaction);
        await gate.ExecuteNonQueryAsync(ct);
        // Also fail closed on a partially restored or older optional schema with no stream row.
        await using var marker=new NpgsqlCommand("SELECT pg_catalog.to_regnamespace('trust_witness_guard') IS NOT NULL OR pg_catalog.to_regnamespace('trust_witness_local') IS NOT NULL",connection,transaction);
        if (await marker.ExecuteScalarAsync(ct) is not false) throw new InvalidOperationException(Required);
    }
}
