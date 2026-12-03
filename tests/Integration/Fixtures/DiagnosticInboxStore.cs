using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Platform.Infrastructure.Secrets;

namespace Platform.Infrastructure.Integrations;



// Requires a separate restricted ingress database login; never expose this object directly to requests.
// Server composition must supply only a verifier-owned result, not request-body tenant data.
internal sealed class DiagnosticInboxStore(NpgsqlDataSource storage, DirectInboxDedupGuard dedup,
    Func<Guid,Guid,Guid,byte[],CancellationToken,Task<DirectInboxTransitResult>> encrypt)
{
    private sealed record Probe(string Status, Guid? InboxId, string? Source, string? Type, string? Pointer, string? Schema);
    internal async Task<DirectEventAdmissionResult> AdmitAsync(DirectVerificationResult verified,CancellationToken ct)
    {
        static DirectEventAdmissionResult Fail(int status,string reason) => new(status,reason,Guid.NewGuid());
        var body=verified.Body;
        if (!verified.Success || body is null || verified.EventId is null || verified.TenantId==Guid.Empty ||
            verified.ConnectionId==Guid.Empty || verified.CredentialReference==Guid.Empty || verified.CredentialVersion<=0 || verified.SchemaVersion<=0)
            return Fail(401,"WEBHOOK_AUTH_INVALID");
        var identityStatus=DirectEventIdentity.Parse(body,verified.EventId,out var identity);
        if (identityStatus==DirectEventIdentityStatus.HeaderIdMismatch) return Fail(400,"EVENT_HEADER_ID_MISMATCH");
        if (identityStatus!=DirectEventIdentityStatus.Valid || identity is null) return Fail(400,"EVENT_SCHEMA_INVALID");
        var digestResult=await DirectInboxPhaseTrace.Await("guard-total",()=>dedup.ComputeAsync(verified.TenantId,verified.ConnectionId,identity.Source,identity.Id,ct));
        if (!digestResult.Success || digestResult.Digest is null) return Fail(503,"INGEST_UNAVAILABLE");
        var digest=digestResult.Digest;var hash=SHA256.HashData(body);
        try
        {
            var probe=await DirectInboxPhaseTrace.Await("probe-total",()=>ReadProbe(verified,digest,hash,ct));
            if (probe.Status=="duplicate") return new(202,"OK",Guid.NewGuid(),probe.InboxId,"duplicate");
            if (probe.Status=="conflict") return Fail(409,"EVENT_ID_CONFLICT");
            if (probe.Status=="inactive") return Fail(403,"CONNECTION_INACTIVE");
            if (probe.Status=="scope_denied") return Fail(403,"EVENT_SCOPE_DENIED");
            if (probe.Status!="new" || probe.Source is null || probe.Type is null || probe.Pointer is null || probe.Schema is null) return Fail(503,"INGEST_UNAVAILABLE");
            if (!DirectEventEnvelope.TryParse(body,verified.EventId,out var envelope) || envelope is null)
                return Fail(400,"EVENT_SCHEMA_INVALID");
            if (envelope.Source!=probe.Source || envelope.Type!=probe.Type) return Fail(403,"EVENT_SCOPE_DENIED");
            if (!DirectInboxPhaseTrace.Run("validation",()=>DirectEventPayloadValidator.Validate(body,verified.EventId,probe.Source,probe.Type,probe.Pointer,Encoding.UTF8.GetBytes(probe.Schema))))
                return Fail(400,"EVENT_SCHEMA_INVALID");
            var inbox=Guid.NewGuid();
            var protectedBody=await DirectInboxPhaseTrace.Await("encrypt",()=>encrypt(verified.TenantId,verified.ConnectionId,inbox,body,ct));
            if (!protectedBody.Success || protectedBody.Ciphertext is null) return Fail(503,"INGEST_UNAVAILABLE");
            await using var connection=await DirectInboxPhaseTrace.Await("storage-acquire",()=>storage.OpenConnectionAsync(ct).AsTask());
            await using var transaction=await DirectInboxPhaseTrace.Await("transaction-begin",()=>connection.BeginTransactionAsync(ct).AsTask());
            await DirectInboxPhaseTrace.Await("set-tenant",()=>SetTenant(connection,transaction,verified.TenantId,ct));
            await using var command=new NpgsqlCommand("SELECT inbox_id,status FROM platform.ingress_direct_inbox_admit($1,$2,$3,$4,$5,$6,$7,$8,$9)",connection,transaction);
            foreach(var value in new object[]{verified.TenantId,verified.ConnectionId,verified.CredentialReference,verified.CredentialVersion,inbox,digest,hash,verified.SchemaVersion,protectedBody.Ciphertext})command.Parameters.AddWithValue(value);
            await using var reader=await DirectInboxPhaseTrace.Await("sql-execute",()=>command.ExecuteReaderAsync(ct));
            if (!await DirectInboxPhaseTrace.Await("sql-read",()=>reader.ReadAsync(ct))) return Fail(503,"INGEST_UNAVAILABLE");
            var resultId=reader.IsDBNull(0)?(Guid?)null:reader.GetGuid(0); var status=reader.GetString(1);
            if (await DirectInboxPhaseTrace.Await("sql-read",()=>reader.ReadAsync(ct))) return Fail(503,"INGEST_UNAVAILABLE");
            await reader.DisposeAsync();
            await DirectInboxPhaseTrace.Await("commit",()=>transaction.CommitAsync(ct));
            return status switch
            {
                "accepted" or "duplicate" when resultId.HasValue => new(202,"OK",Guid.NewGuid(),resultId,status),
                "conflict" => Fail(409,"EVENT_ID_CONFLICT"),
                "inactive" => Fail(403,"CONNECTION_INACTIVE"),
                "scope_denied" => Fail(403,"EVENT_SCOPE_DENIED"),
                _ => Fail(503,"INGEST_UNAVAILABLE")
            };
        }
        catch (OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception ex) when(ex is NpgsqlException or TimeoutException or IOException or HttpRequestException or InvalidOperationException)
        { return Fail(503,"INGEST_UNAVAILABLE"); }
    }
    private async Task<Probe> ReadProbe(DirectVerificationResult verified,byte[] digest,byte[] hash,CancellationToken ct)
    {
        await using var connection=await DirectInboxPhaseTrace.Await("storage-acquire",()=>storage.OpenConnectionAsync(ct).AsTask());await using var transaction=await DirectInboxPhaseTrace.Await("transaction-begin",()=>connection.BeginTransactionAsync(ct).AsTask());
        await DirectInboxPhaseTrace.Await("set-tenant",()=>SetTenant(connection,transaction,verified.TenantId,ct));
        await using var command=new NpgsqlCommand("SELECT status,inbox_id,catalog_source,catalog_type,email_pointer,data_schema FROM platform.ingress_direct_inbox_probe($1,$2,$3,$4,$5,$6,$7)",connection,transaction);
        foreach(var value in new object[]{verified.TenantId,verified.ConnectionId,verified.CredentialReference,verified.CredentialVersion,digest,hash,verified.SchemaVersion})command.Parameters.AddWithValue(value);
        await using var reader=await DirectInboxPhaseTrace.Await("sql-execute",()=>command.ExecuteReaderAsync(ct));
        if (!await DirectInboxPhaseTrace.Await("sql-read",()=>reader.ReadAsync(ct))) return new("unavailable",null,null,null,null,null);
        var result=new Probe(reader.GetString(0),reader.IsDBNull(1)?null:reader.GetGuid(1),reader.IsDBNull(2)?null:reader.GetString(2),reader.IsDBNull(3)?null:reader.GetString(3),reader.IsDBNull(4)?null:reader.GetString(4),reader.IsDBNull(5)?null:reader.GetString(5));
        if(await DirectInboxPhaseTrace.Await("sql-read",()=>reader.ReadAsync(ct))) return new("unavailable",null,null,null,null,null);
        await reader.DisposeAsync();await DirectInboxPhaseTrace.Await("commit",()=>transaction.CommitAsync(ct));return result;
    }
    private static async Task SetTenant(NpgsqlConnection connection,NpgsqlTransaction transaction,Guid tenant,CancellationToken ct)
    {
        await using var command=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",connection,transaction);
        command.Parameters.AddWithValue(tenant.ToString());await command.ExecuteNonQueryAsync(ct);
    }
}
