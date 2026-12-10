using System.Security.Cryptography;
using Npgsql;
using Platform.Infrastructure.Secrets;

namespace Platform.Infrastructure.Integrations;

internal sealed record DirectInboxRotationResult(bool Success, string Reason, Guid CorrelationId);

// Internal primitive: an operator-facing role, scheduling and authorization are not yet wired.
internal sealed class DirectInboxRotation(
    NpgsqlDataSource database,
    Func<Guid,Guid,Guid,string,CancellationToken,Task<DirectInboxTransitResult>> decrypt,
    Func<Guid,Guid,Guid,byte[],CancellationToken,Task<DirectInboxTransitResult>> encrypt)
{
    internal async Task<DirectInboxRotationResult> RotateAsync(Guid tenant,Guid inbox,Guid correlation,CancellationToken ct)
    {
        DirectInboxRotationResult Fail(string reason) => new(false,reason,correlation==Guid.Empty?Guid.NewGuid():correlation);
        if(tenant==Guid.Empty||inbox==Guid.Empty||correlation==Guid.Empty) return Fail("DIRECT_ROTATION_ARGUMENT_INVALID");
        byte[]? plain=null;
        try
        {
            Guid connection;string cipher;
            await using(var db=await database.OpenConnectionAsync(ct))
            await using(var tx=await db.BeginTransactionAsync(ct))
            {
                await using(var context=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",db,tx)){context.Parameters.AddWithValue(tenant.ToString("D"));await context.ExecuteNonQueryAsync(ct);}
                var prior=await FindReceiptAsync(db,tx,tenant,correlation,ct);
                if(prior is not null) return prior.InboxId==inbox ? new(true,prior.Reason,correlation) : Fail("DIRECT_ROTATION_OPERATION_CONFLICT");
                await using(var query=new NpgsqlCommand("SELECT i.connection_id,i.ciphertext FROM integration.direct_event_inbox i JOIN integration.direct_connections c ON (c.tenant_id,c.id)=(i.tenant_id,i.connection_id) WHERE (i.tenant_id,i.id)=($1,$2) AND c.state='active' AND NOT i.legal_hold AND i.ciphertext IS NOT NULL",db,tx))
                {
                    query.Parameters.AddWithValue(tenant);query.Parameters.AddWithValue(inbox);
                    await using var reader=await query.ExecuteReaderAsync(ct);
                    if(!await reader.ReadAsync(ct)) return Fail("DIRECT_ROTATION_NOT_ELIGIBLE");
                    connection=reader.GetGuid(0);cipher=reader.GetString(1);
                }
                await tx.CommitAsync(ct);
            }
            DirectInboxTransitResult decoded;
            try { decoded=await decrypt(tenant,connection,inbox,cipher,ct); }
            catch(Exception) when(!ct.IsCancellationRequested) { return Fail("DIRECT_ROTATION_UNAVAILABLE"); }
            if(!decoded.Success||decoded.Plaintext is null) return Fail("DIRECT_ROTATION_UNAVAILABLE");
            plain=decoded.Plaintext;
            DirectInboxTransitResult encoded;
            try { encoded=await encrypt(tenant,connection,inbox,plain,ct); }
            catch(Exception) when(!ct.IsCancellationRequested) { return Fail("DIRECT_ROTATION_UNAVAILABLE"); }
            if(!encoded.Success||string.IsNullOrEmpty(encoded.Ciphertext)) return Fail("DIRECT_ROTATION_UNAVAILABLE");
            await using(var db=await database.OpenConnectionAsync(ct))
            await using(var tx=await db.BeginTransactionAsync(ct))
            {
                await using(var context=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",db,tx)){context.Parameters.AddWithValue(tenant.ToString("D"));await context.ExecuteNonQueryAsync(ct);}
                await using var swap=new NpgsqlCommand("SELECT integration.rotate_direct_inbox_payload($1,$2,$3,$4,$5,$6)",db,tx);
                swap.Parameters.AddWithValue(tenant);swap.Parameters.AddWithValue(inbox);swap.Parameters.AddWithValue(connection);swap.Parameters.AddWithValue(cipher);swap.Parameters.AddWithValue(encoded.Ciphertext);swap.Parameters.AddWithValue(correlation);
                if(await swap.ExecuteScalarAsync(ct) is not true)
                {
                    var prior=await FindReceiptAsync(db,tx,tenant,correlation,ct);
                    return prior?.InboxId==inbox ? new(true,prior.Reason,correlation) : prior is not null ? Fail("DIRECT_ROTATION_OPERATION_CONFLICT") : Fail("DIRECT_ROTATION_STALE");
                }
                await tx.CommitAsync(ct);
            }
            return new(true,SameKeyVersion(cipher,encoded.Ciphertext)?"DIRECT_ROTATION_CURRENT":"OK",correlation);
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(Exception ex) when(ex is NpgsqlException or IOException or TimeoutException or InvalidOperationException or OperationCanceledException or HttpRequestException)
        {return Fail("DIRECT_ROTATION_UNAVAILABLE");}
        finally {if(plain is not null) CryptographicOperations.ZeroMemory(plain);}
    }
    private static bool SameKeyVersion(string left,string right)
    {
        var a=left.Split(':',3);var b=right.Split(':',3);
        return a.Length==3&&b.Length==3&&a[0]=="vault"&&b[0]=="vault"&&a[1]==b[1];
    }
    private sealed record Receipt(Guid InboxId,string Reason);
    private static async Task<Receipt?> FindReceiptAsync(NpgsqlConnection db,NpgsqlTransaction tx,Guid tenant,Guid correlation,CancellationToken ct)
    {
        await using var query=new NpgsqlCommand("SELECT inbox_id,previous_key_version,new_key_version FROM integration.direct_inbox_rotation_audit WHERE tenant_id=$1 AND correlation_id=$2",db,tx);
        query.Parameters.AddWithValue(tenant);query.Parameters.AddWithValue(correlation);
        await using var reader=await query.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetGuid(0),reader.GetInt32(1)==reader.GetInt32(2)?"DIRECT_ROTATION_CURRENT":"OK") : null;
    }

}
