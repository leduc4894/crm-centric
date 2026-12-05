using System.Security.Cryptography;
using Npgsql;
using Platform.Infrastructure.Secrets;
using static Platform.Infrastructure.Integrations.ChallengeDatabase;

namespace Platform.Infrastructure.Integrations;

public sealed class InstallationChallengePreparer(NpgsqlDataSource database,
    Func<Guid, Guid, SecretDirection, IOperationSecretStore> resolve, byte[] macKey)
{
    private sealed record Input(Guid Operation, InstallationChallenge Request, Guid Reference, Guid Credential, byte[] Mac);

    private readonly ChallengeDatabase transactions = new(database);
    private readonly SecretProvisioner ownership = new(database, resolve, macKey);

    public async Task<ChallengeOutcome> ProcessAsync(Guid tenant, CancellationToken ct)
    {
        var correlation = Guid.NewGuid();
        Guid? operation = null;
        try
        {
            var initial = await transactions.InTenantAsync(tenant, (conn, tx) => Read(conn, tx, tenant, null, ct), ct);
            if (initial == null) return new("CHALLENGE_IDLE", null, correlation);
            operation = initial.Operation;
            if (initial.Request.Validate(DateTimeOffset.UtcNow.ToUnixTimeSeconds()) is { } invalid) return new(invalid, operation, correlation);
            var stored = await resolve(tenant, initial.Request.InstallationId, SecretDirection.Inbound)
                .ReadAsync(SecretReference.Restore(initial.Reference), ct);
            if (stored.Status != SecretStatus.Success || stored.OperationId != initial.Credential || stored.Version != 1 || stored.Value.Length < 32 ||
                !CryptographicOperations.FixedTimeEquals(ownership.PayloadMac(tenant, initial.Credential, stored.Value), initial.Mac))
                return new("CHALLENGE_KEY_UNAVAILABLE", operation, correlation);

            var proof = initial.Request.ExpectedProof(stored.Value.Span);
            var fences = new Guid[3];
            var commitments = new byte[3][];
            try
            {
                for (var i = 0; i < fences.Length; i++)
                {
                    fences[i] = Guid.NewGuid();
                    var ticket = InstallationChallenge.AttemptTicket(initial.Operation, fences[i], proof);
                    try { commitments[i] = SHA256.HashData(ticket); }
                    finally { CryptographicOperations.ZeroMemory(ticket); }
                }
            }
            finally { CryptographicOperations.ZeroMemory(proof); }

            var result = await transactions.InTenantAsync(tenant, async (conn, tx) =>
            {
                var current = await Read(conn, tx, tenant, initial.Operation, ct);
                if (current == null || current.Request != initial.Request || current.Reference != initial.Reference ||
                    current.Credential != initial.Credential || !CryptographicOperations.FixedTimeEquals(current.Mac, initial.Mac))
                    return "CHALLENGE_STALE";
                await using var seal = Query(conn, tx, "SELECT platform.seal_initial_challenge($1,$2,$3,$4,$5,$6,$7)",
                    tenant, initial.Operation, initial.Reference, initial.Credential, initial.Mac, fences, commitments);
                return (string)(await seal.ExecuteScalarAsync(ct))!;
            }, ct);
            return new(result, operation, correlation);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InsufficientPrivilege && error.MessageText == "CHALLENGE_AUTHORITY_DENIED")
        {
            return new("CHALLENGE_AUTHORITY_DENIED", operation, correlation);
        }
        catch (Exception error) when (error is NpgsqlException or HttpRequestException or TimeoutException)
        {
            return new("CHALLENGE_PREPARATION_UNAVAILABLE", operation, correlation);
        }
    }

    private static async Task<Input?> Read(NpgsqlConnection conn, NpgsqlTransaction tx, Guid tenant, Guid? target, CancellationToken ct)
    {
        await using var cmd = Query(conn, tx, "SELECT * FROM platform.initial_challenge_preparation($1,$2)", tenant, (object?)target ?? DBNull.Value);
        cmd.Parameters[1].NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var challenge = new InstallationChallenge(tenant, r.GetGuid(1), r.GetGuid(2), r.GetString(3), r.GetString(4), r.GetString(5),
            Convert.ToHexStringLower(r.GetFieldValue<byte[]>(6)), Convert.ToHexStringLower(r.GetFieldValue<byte[]>(7)), r.GetInt64(8), r.GetInt64(9));
        return new(r.GetGuid(0), challenge, r.GetGuid(10), r.GetGuid(11), r.GetFieldValue<byte[]>(12));
    }
}
