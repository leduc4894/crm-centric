using System.Data;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Internal transactional primitive. The caller must authenticate and isolate
// the operator, verify the schema/definitions and commit before acknowledgement.
// This method does not grant an operator role or register a production path.
internal static class InstallationOperatorBootstrap
{
    internal static async Task<(long Trust,long Egress)> ApplyAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,
        byte[] trust,string[] origins,string[] networks,long expectedTrust,long expectedEgress,Guid correlation,CancellationToken ct)
    {
        if (transaction.Connection!=connection || transaction.IsolationLevel!=IsolationLevel.ReadCommitted ||
            expectedTrust<0 || expectedTrust==long.MaxValue || expectedEgress<0 || correlation==Guid.Empty ||
            trust is null || origins is null || networks is null)
            throw new InvalidOperationException("INSTALL_OPERATOR_CONFIGURATION_INVALID");
        await ReceiverTrustCutover.RequireLocalWriteAllowedAsync(connection,transaction,ct);
        var snapshot=trust.ToArray(); var requestedOrigins=origins.ToArray(); var requestedNetworks=networks.ToArray();
        _=InstallationTrustSnapshotParser.Parse(expectedTrust+1,snapshot);
        var validatedOrigins=InstallationEgressPolicyProfile.Validate(requestedOrigins);
        await using (var owner=new NpgsqlCommand("SELECT current_user=pg_catalog.pg_get_userbyid(nspowner) FROM pg_catalog.pg_namespace WHERE nspname='platform'",connection,transaction))
            if (await owner.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("INSTALL_OPERATOR_ROLE_UNSAFE");
        // A single statement prevents cancellation between two separate writes.
        // The dependency on the materialized trust CTE fixes lock order.
        await using var command=new NpgsqlCommand("""
            WITH trust AS MATERIALIZED (
              SELECT platform.replace_installation_trust(@snapshot,@correlation,@trustExpected) AS revision
            ), policy AS MATERIALIZED (
              SELECT platform.replace_installation_egress_policy_with_networks(@origins,@networks,@correlation,@egressExpected) AS revision
              FROM trust
            )
            SELECT trust.revision,policy.revision FROM trust CROSS JOIN policy
            """,connection,transaction);
        command.Parameters.AddWithValue("snapshot",snapshot); command.Parameters.AddWithValue("correlation",correlation);
        command.Parameters.AddWithValue("trustExpected",expectedTrust); command.Parameters.AddWithValue("egressExpected",expectedEgress);
        command.Parameters.AddWithValue("origins",validatedOrigins); command.Parameters.AddWithValue("networks",requestedNetworks);
        await using var reader=await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("INSTALL_OPERATOR_UNAVAILABLE");
        return (reader.GetInt64(0),reader.GetInt64(1));
    }
}
