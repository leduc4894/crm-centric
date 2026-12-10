using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Platform.Infrastructure.Secrets;

public sealed class OpenBaoDirectSecretCleanup(OpenBaoIdentity identity, Guid tenant, Guid connection, string slot,
    ILogger<OpenBaoDirectSecretCleanup> logger)
{
    private readonly string scope = tenant != Guid.Empty && connection != Guid.Empty && slot is "inbound-hmac" or "outbound-api-key"
        ? $"direct/{tenant:D}/{connection:D}/{slot}" : throw new ArgumentException("Invalid direct credential scope.");

    public async Task<bool> DeleteAsync(Guid operation, CancellationToken ct)
    {
        if (operation == Guid.Empty) return false;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"v1/secret/destroy/{scope}/{operation:D}");
        request.Content = JsonContent.Create(new { versions = new[] { 1 } });
        try
        {
            using var response = await identity.SendAsync(request, ct);
            return response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound;
        }
        catch (BaoFailure ex)
        {
            var reason=ex.Status==SecretStatus.OperatorRequired ? "OPENBAO_REISSUE_REQUIRED" : "DIRECT_CREDENTIAL_CLEANUP_UNAVAILABLE";
            logger.LogWarning("Direct credential cleanup failed {Reason} {CorrelationId}", reason, Guid.NewGuid());
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Direct credential cleanup failed {Reason} {CorrelationId}", "DIRECT_CREDENTIAL_CLEANUP_UNAVAILABLE", Guid.NewGuid());
            return false;
        }
    }
}

public sealed record DirectCleanupCursor(Guid Connection, Guid Operation);
public sealed record DirectCleanupPage(int Processed, int RetryRequired, DirectCleanupCursor? Next);

// The scheduler must revisit every terminal operation indefinitely: a delayed provider write may arrive after an earlier sweep.
public sealed class DirectCredentialCleanup(NpgsqlDataSource workerDatabase, Func<Guid, Guid, string, OpenBaoDirectSecretCleanup> resolve)
{
    public async Task<DirectCleanupPage> SweepPageAsync(Guid tenant, DirectCleanupCursor? after, int size, CancellationToken ct)
    {
        if (tenant == Guid.Empty || size is < 1 or > 100) throw new ArgumentException("Invalid cleanup page.");
        var candidates = new List<DirectCleanupCursor>();
        await using (var db = await workerDatabase.OpenConnectionAsync(ct))
        await using (var tx = await db.BeginTransactionAsync(ct))
        {
            await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", db, tx))
            { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(ct); }
            await using var query = new NpgsqlCommand("SELECT connection_id,operation_id FROM platform.direct_cleanup_candidates($1,$2,$3,$4)", db, tx);
            query.Parameters.AddWithValue(tenant);
            query.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, Value = (object?)after?.Connection ?? DBNull.Value });
            query.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid, Value = (object?)after?.Operation ?? DBNull.Value });
            query.Parameters.AddWithValue(size);
            await using (var rows = await query.ExecuteReaderAsync(ct)) while (await rows.ReadAsync(ct)) candidates.Add(new(rows.GetGuid(0), rows.GetGuid(1)));
            await tx.CommitAsync(ct);
        }
        var retry = 0;
        foreach (var candidate in candidates)
        {
            await ExpireAsync(tenant,candidate.Connection,candidate.Operation,ct);
            if (await SweepAsync(tenant,candidate.Connection,candidate.Operation,ct) == "retry_required") retry++;
        }
        return new(candidates.Count,retry,candidates.Count == size ? candidates[^1] : null);
    }

    public async Task<string> ExpireAsync(Guid tenant, Guid connection, Guid operation, CancellationToken ct)
    {
        await using var db = await workerDatabase.OpenConnectionAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", db, tx))
        { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(ct); }
        await using var query = new NpgsqlCommand("SELECT platform.expire_direct_credential($1,$2,$3,$4)", db, tx);
        query.Parameters.AddWithValue(tenant); query.Parameters.AddWithValue(connection); query.Parameters.AddWithValue(operation); query.Parameters.AddWithValue(Guid.NewGuid());
        var state = (string)(await query.ExecuteScalarAsync(ct))!;
        await tx.CommitAsync(ct);
        return state;
    }

    public async Task<string> SweepAsync(Guid tenant, Guid connection, Guid operation, CancellationToken ct)
    {
        string? slot;
        await using (var db = await workerDatabase.OpenConnectionAsync(ct))
        await using (var tx = await db.BeginTransactionAsync(ct))
        {
            await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", db, tx))
            { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(ct); }
            await using var query = new NpgsqlCommand("SELECT platform.direct_credential_cleanup_slot($1,$2,$3)", db, tx);
            query.Parameters.AddWithValue(tenant); query.Parameters.AddWithValue(connection); query.Parameters.AddWithValue(operation);
            slot = await query.ExecuteScalarAsync(ct) as string;
            await tx.CommitAsync(ct);
        }
        if (slot is null) return "protected";
        return await resolve(tenant, connection, slot).DeleteAsync(operation, ct) ? "cleaned" : "retry_required";
    }
}
