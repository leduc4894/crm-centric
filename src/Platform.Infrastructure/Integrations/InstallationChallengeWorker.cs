using System.Security.Cryptography;
using Npgsql;
using static Platform.Infrastructure.Integrations.ChallengeDatabase;

namespace Platform.Infrastructure.Integrations;

public sealed record ChallengeOutcome(string Reason, Guid? OperationId, Guid CorrelationId);

public sealed class InstallationChallengeWorker(NpgsqlDataSource database, EndpointPolicy endpoints)
{
    private sealed record Reservation(Guid Operation, Guid? Fence, string Reason);
    private sealed record Evidence(InstallationChallenge Request, byte[] Commitment);
    private readonly ChallengeDatabase transactions = new(database);

    public async Task<ChallengeOutcome> ProcessAsync(Guid tenant, CancellationToken cancellation)
    {
        var correlation = Guid.NewGuid();
        Guid? operation = null, attemptedFence = null;
        if (tenant == Guid.Empty) return new("CHALLENGE_BINDING_INVALID", null, correlation);
        try
        {
            var reservation = await transactions.InTenantAsync<Reservation?>(tenant, async (conn, tx) =>
            {
                await using var command = Query(conn, tx, "SELECT * FROM platform.reserve_initial_challenge($1,$2)", tenant, correlation);
                await using var reader = await command.ExecuteReaderAsync(cancellation);
                if (!await reader.ReadAsync(cancellation)) return null;
                operation = reader.GetGuid(0);
                attemptedFence = reader.IsDBNull(1) ? null : reader.GetGuid(1);
                return new(operation.Value, attemptedFence, reader.GetString(2));
            }, cancellation);
            if (reservation is null) return new("CHALLENGE_IDLE", null, correlation);
            operation = reservation.Operation;
            if (reservation.Fence is not { } fence) return new(reservation.Reason, operation, correlation);
            var evidence = await transactions.InTenantAsync(tenant, (conn, tx) => ReadEvidence(conn, tx, tenant, reservation.Operation, fence, cancellation), cancellation);
            ChallengeReply reply = evidence == null ? new("CHALLENGE_BINDING_INVALID", []) : await endpoints.PostChallengeAsync(evidence.Request, cancellation);
            var outcome = await transactions.InTenantAsync(tenant, async (conn, tx) =>
            {
                string? reason = reply.Reason;
                if (reason == null)
                {
                    var current = await ReadEvidence(conn, tx, tenant, reservation.Operation, fence, cancellation);
                    if (current == null || evidence == null || current.Request != evidence.Request) reason = "CHALLENGE_BINDING_INVALID";
                    else
                    {
                        reason = current.Request.Validate(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                        if (reason == null)
                        {
                            reason = current.Request.ReadProof(reply.Body, out var proof);
                            if (reason == null)
                            {
                                var ticket = InstallationChallenge.AttemptTicket(reservation.Operation, fence, proof!);
                                CryptographicOperations.ZeroMemory(proof!);
                                try
                                {
                                    if (CryptographicOperations.FixedTimeEquals(SHA256.HashData(ticket), current.Commitment))
                                    {
                                        await using var consume = Query(conn, tx, "SELECT platform.consume_initial_challenge($1,$2,$3,$4,$5)",
                                            tenant, reservation.Operation, fence, ticket, correlation);
                                        return (string)(await consume.ExecuteScalarAsync(cancellation))!;
                                    }
                                    reason = "CHALLENGE_PROOF_INVALID";
                                }
                                finally { CryptographicOperations.ZeroMemory(ticket); }
                            }
                        }
                    }
                }
                var delay = reply.RetryAfter is { } after ? (int)Math.Clamp(Math.Ceiling(after.TotalSeconds), 0, 300) : 1;
                await using var finish = Query(conn, tx, "SELECT platform.finish_initial_challenge($1,$2,$3,$4,$5,$6)",
                    tenant, reservation.Operation, fence, reason, delay, correlation);
                return (string)(await finish.ExecuteScalarAsync(cancellation))!;
            }, cancellation);
            return new(outcome, operation, correlation);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InsufficientPrivilege && error.MessageText == "CHALLENGE_AUTHORITY_DENIED")
        {
            return new("CHALLENGE_AUTHORITY_DENIED", operation, correlation);
        }
        catch (Exception error) when (error is NpgsqlException or HttpRequestException or TimeoutException)
        {
            if (operation is { } known && attemptedFence is { } attempt)
            {
                try
                {
                    var recorded = await transactions.InTenantAsync<ChallengeOutcome?>(tenant, async (conn, tx) =>
                    {
                        await using var command = Query(conn, tx, "SELECT * FROM platform.initial_challenge_result($1,$2,$3)", tenant, known, attempt);
                        await using var reader = await command.ExecuteReaderAsync(cancellation);
                        return await reader.ReadAsync(cancellation) ? new(reader.GetString(0), known, reader.GetGuid(1)) : null;
                    }, cancellation);
                    if (recorded != null) return recorded;
                }
                catch (Exception lookupError) when (lookupError is NpgsqlException or TimeoutException)
                {
                    return new("CHALLENGE_OUTCOME_UNKNOWN", known, correlation);
                }
            }
            return new("CHALLENGE_OUTCOME_UNKNOWN", operation, correlation);
        }
    }

    private static async Task<Evidence?> ReadEvidence(NpgsqlConnection conn, NpgsqlTransaction tx, Guid tenant, Guid op, Guid fence, CancellationToken cancellation)
    {
        await using var command = Query(conn, tx, "SELECT * FROM platform.initial_challenge_evidence($1,$2,$3)", tenant, op, fence);
        await using var reader = await command.ExecuteReaderAsync(cancellation);
        if (!await reader.ReadAsync(cancellation)) return null;
        var challenge = new InstallationChallenge(tenant, reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
            Convert.ToHexStringLower(reader.GetFieldValue<byte[]>(5)), Convert.ToHexStringLower(reader.GetFieldValue<byte[]>(6)), reader.GetInt64(7), reader.GetInt64(8));
        return new(challenge, reader.GetFieldValue<byte[]>(9));
    }

}
