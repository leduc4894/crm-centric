using Npgsql;

namespace Platform.Infrastructure.Persistence;

public static class MembershipHistory
{
    // The recovery operator must exclude writers on both installations for the duration of admission.
    public static async Task<long?> ReconcileAsync(string crm, string witness, Guid tenant, Guid stream, CancellationToken ct)
    {
        try
        {
            byte[] state, history;
            await using (var local = new NpgsqlConnection(crm))
            {
                await local.OpenAsync(ct);
                await using var snapshot = new NpgsqlCommand("SELECT * FROM membership_cutover.recovery_snapshot($1)", local);
                snapshot.Parameters.Add(new NpgsqlParameter { Value = tenant });
                await using var rows = await snapshot.ExecuteReaderAsync(ct);
                if (!await rows.ReadAsync(ct) || rows.IsDBNull(0) || rows.IsDBNull(1)) return null;
                state = rows.GetFieldValue<byte[]>(0);
                history = rows.GetFieldValue<byte[]>(1);
            }
            await using var remote = new NpgsqlConnection(witness);
            await remote.OpenAsync(ct);
            await using var verify = new NpgsqlCommand("SELECT membership_witness.verify_history($1,$2,$3,$4)", remote);
            foreach (var value in new object[] { stream, tenant, state, history })
                verify.Parameters.Add(new NpgsqlParameter { Value = value });
            return await verify.ExecuteScalarAsync(ct) as long?;
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException) { return null; }
    }
}
