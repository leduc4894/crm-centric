using Platform.Infrastructure.Crm;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Platform.Infrastructure.Secrets;

namespace Platform.Infrastructure.Integrations;

internal sealed record ProjectionLease(Guid InboxId, Guid LeaseToken)
{
    public override string ToString() => $"ProjectionLease {{ InboxId = {InboxId} }}";
}
internal sealed record ProjectionResult(Guid InboxId, string Reason, Guid CorrelationId, Guid? ConnectionId = null,
    string? Source = null, string? Type = null, string? OccurredAt = null, Guid? ContactId = null, long? ContactVersion = null);

internal sealed class DirectTimelineProjection(NpgsqlDataSource database,
    Func<Guid, Guid, Guid, string, CancellationToken, Task<DirectInboxTransitResult>> decrypt)
{
    private async Task<T> InTenant<T>(Guid tenant, Func<NpgsqlConnection,NpgsqlTransaction,Task<T>> execute, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var context = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", connection, transaction);
        context.Parameters.AddWithValue(tenant.ToString("D"));
        await context.ExecuteNonQueryAsync(ct);
        var result = await execute(connection,transaction);
        await transaction.CommitAsync(ct);
        return result;
    }

    internal Task<ProjectionLease?> ClaimAsync(Guid tenantId,string workerId,TimeSpan lease,CancellationToken ct)
    {
        if (tenantId==Guid.Empty || string.IsNullOrEmpty(workerId) || workerId.Length>128 ||
            lease.Ticks%TimeSpan.TicksPerSecond!=0 || lease.TotalSeconds is <1 or >300)
            throw new ArgumentException("DIRECT_LEASE_ARGUMENT_INVALID");
        return InTenant(tenantId,async (connection,transaction) => {
            await using var command=new NpgsqlCommand("SELECT inbox_id,lease_token FROM platform.claim_direct_projection($1,$2,$3)",connection,transaction);
            command.Parameters.AddWithValue(tenantId);
            command.Parameters.AddWithValue(workerId);
            command.Parameters.AddWithValue((int)lease.TotalSeconds);
            await using var rows=await command.ExecuteReaderAsync(ct);
            return await rows.ReadAsync(ct) ? new ProjectionLease(rows.GetGuid(0),rows.GetGuid(1)) : null;
        },ct);
    }

    private sealed record Snapshot(Guid Connection,string Cipher,string Source,string Type,string Pointer,byte[] BodyHash)
    {
        public override string ToString() => "Projection snapshot";
    }

    internal async Task<ProjectionResult> PrepareAsync(Guid tenantId,ProjectionLease lease,CancellationToken ct)
    {
        var correlation=Guid.NewGuid();
        ProjectionResult Fail(string reason) => new(lease.InboxId,reason,correlation);
        try
        {
            var snapshot=await InTenant(tenantId,async (connection,transaction) => {
                await using var command=new NpgsqlCommand("SELECT connection_id,ciphertext,source,event_type,email_pointer,body_hash FROM platform.read_direct_projection($1,$2,$3)",connection,transaction);
                command.Parameters.AddWithValue(tenantId);
                command.Parameters.AddWithValue(lease.InboxId);
                command.Parameters.AddWithValue(lease.LeaseToken);
                await using var rows=await command.ExecuteReaderAsync(ct);
                return await rows.ReadAsync(ct) ? new Snapshot(rows.GetGuid(0),rows.GetString(1),rows.GetString(2),rows.GetString(3),rows.GetString(4),rows.GetFieldValue<byte[]>(5)) : null;
            },ct);
            if(snapshot is null) return Fail("EVENT_REVIEW_LEASE_INVALID");
            var plain=await decrypt(tenantId,snapshot.Connection,lease.InboxId,snapshot.Cipher,ct);
            if(plain.Plaintext is not {} bytes) return Fail("EVENT_REVIEW_UNAVAILABLE");
            try
            {
                if(!plain.Success || !CryptographicOperations.FixedTimeEquals(snapshot.BodyHash,SHA256.HashData(bytes)))
                    return Fail("EVENT_REVIEW_UNAVAILABLE");
                using var document=JsonDocument.Parse(bytes);
                var root=document.RootElement;
                var occurred=root.GetProperty("time").GetString()!;
                if(root.GetProperty("source").GetString()!=snapshot.Source || root.GetProperty("type").GetString()!=snapshot.Type)
                    return Fail("EVENT_REVIEW_UNAVAILABLE");
                var email=DirectEventPayloadValidator.ReadEmail(root.GetProperty("data"),snapshot.Pointer)?.Trim(' ');
                if(email is null || !ContactEmail.IsValid(email))
                    email=null;
                return await InTenant(tenantId,async (connection,transaction) => {
                    await using var command=new NpgsqlCommand("SELECT reason,contact_id,contact_version FROM platform.publish_direct_projection($1,$2,$3,$4,$5,$6)",connection,transaction);
                    command.Parameters.AddWithValue(tenantId);
                    command.Parameters.AddWithValue(lease.InboxId);
                    command.Parameters.AddWithValue(lease.LeaseToken);
                    command.Parameters.AddWithValue(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot.Cipher)));
                    command.Parameters.AddWithValue(occurred);
                    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType=NpgsqlDbType.Text,Value=(object?)email ?? DBNull.Value });
                    await using var rows=await command.ExecuteReaderAsync(ct);
                    if(!await rows.ReadAsync(ct)) return Fail("EVENT_REVIEW_LEASE_INVALID");
                    return new ProjectionResult(lease.InboxId,rows.GetString(0),correlation,snapshot.Connection,snapshot.Source,
                        snapshot.Type,occurred,rows.IsDBNull(1)?null:rows.GetGuid(1),rows.IsDBNull(2)?null:rows.GetInt64(2));
                },ct);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception ex) when(ex is NpgsqlException or IOException or TimeoutException or OperationCanceledException or
            HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException)
        { return Fail("EVENT_REVIEW_UNAVAILABLE"); }
    }
}
