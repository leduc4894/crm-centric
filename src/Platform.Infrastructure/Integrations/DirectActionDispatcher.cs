using Npgsql;
using Platform.Infrastructure.Secrets;
using System.Security.Cryptography;

namespace Platform.Infrastructure.Integrations;

internal sealed record DirectActionClaim(Guid ActionId, Guid LeaseToken);
internal sealed class DirectActionDispatchException(string reason, Guid correlation) : Exception(reason)
{
    internal Guid CorrelationId { get; } = correlation;
}

// Construct only with a restricted worker identity authorized for the server-selected tenant.
internal sealed record DirectActionDispatchResult(string Status, string Reason, Guid CorrelationId, int? HttpStatus = null, byte[]? Response = null)
{
    public override string ToString() => $"DirectActionDispatchResult {{ Status = {Status}, Reason = {Reason}, CorrelationId = {CorrelationId}, HttpStatus = {HttpStatus} }}";
}
internal sealed class DirectActionDispatcher(NpgsqlDataSource database)
{
    private readonly DirectActionTransit? transit;
    private readonly EndpointPolicy? policy;
    private readonly Func<Guid,Guid,IDirectOperationSecretStore>? resolveSecret;
    internal DirectActionDispatcher(NpgsqlDataSource db, DirectActionTransit actionTransit, EndpointPolicy endpointPolicy,
        Func<Guid,Guid,IDirectOperationSecretStore> secretFactory) : this(db)
        => (transit,policy,resolveSecret)=(actionTransit,endpointPolicy,secretFactory);

    private sealed record LeasedAction(Guid Connection, int CatalogVersion, string Origin, string Method, string Path, string Ciphertext, byte[] Hash, Guid Credential, string Guarantee);

    internal async Task<DirectActionDispatchResult> DispatchAsync(Guid tenantId, Guid actionId, Guid leaseToken, CancellationToken ct)
    {
        DirectActionDispatchResult Fail(string status,string reason) => new(status,reason,Guid.NewGuid());
        if (tenantId==Guid.Empty || actionId==Guid.Empty || leaseToken==Guid.Empty || transit is null || policy is null || resolveSecret is null)
            return Fail("unavailable","DIRECT_ACTION_ARGUMENT_INVALID");
        byte[]? key=null,body=null;
        try
        {
            LeasedAction? action;
            await using(var connection=await database.OpenConnectionAsync(ct))
            await using(var tx=await connection.BeginTransactionAsync(ct))
            {
                await SetTenant(connection,tx,tenantId,ct);
                await using var query=new NpgsqlCommand("SELECT connection_id,catalog_version,origin,method,path,ciphertext,payload_hash,credential_reference,delivery_guarantee FROM platform.read_direct_action_lease($1,$2,$3)",connection,tx);
                foreach(var v in new[]{tenantId,actionId,leaseToken})query.Parameters.AddWithValue(v);
                await using(var reader=await query.ExecuteReaderAsync(ct))
                {
                    action=await reader.ReadAsync(ct) ? new(reader.GetGuid(0),reader.GetInt32(1),reader.GetString(2),reader.GetString(3),reader.GetString(4),reader.GetString(5),reader.GetFieldValue<byte[]>(6),reader.GetGuid(7),reader.GetString(8)) : null;
                }
                await tx.CommitAsync(ct);
            }
            if(action is null) return Fail("unavailable","DIRECT_ACTION_LEASE_UNAVAILABLE");
            var secret=await resolveSecret(tenantId,action.Connection).ReadAsync(action.Credential,ct);
            if(secret.Status!=SecretStatus.Success || secret.OperationId!=action.Credential) return Fail("unavailable","DIRECT_ACTION_CREDENTIAL_UNAVAILABLE");
            key=secret.Value.ToArray();
            var decoded=await transit.DecryptAsync(tenantId,action.Connection,actionId,action.CatalogVersion,action.Ciphertext,ct);
            if(!decoded.Success || decoded.Plaintext is null) return Fail("unavailable","DIRECT_ACTION_PAYLOAD_UNAVAILABLE");
            body=decoded.Plaintext;
            if(!CryptographicOperations.FixedTimeEquals(SHA256.HashData(body),action.Hash)) return Fail("unavailable","DIRECT_ACTION_PAYLOAD_INVALID");
            string status;
            await using(var connection=await database.OpenConnectionAsync(ct))
            await using(var tx=await connection.BeginTransactionAsync(ct))
            {
                await SetTenant(connection,tx,tenantId,ct);
                await using var command=new NpgsqlCommand("SELECT status FROM platform.permit_direct_action($1,$2,$3)",connection,tx);
                foreach(var v in new[]{tenantId,actionId,leaseToken})command.Parameters.AddWithValue(v);
                status=(string?)(await command.ExecuteScalarAsync(ct)) ?? "unavailable";
                await tx.CommitAsync(ct);
            }
            if(status!="permitted") return Fail(status=="inactive"?"inactive":"unavailable",status=="inactive"?"CONNECTION_INACTIVE":"DIRECT_ACTION_LEASE_UNAVAILABLE");
            try
            {
                var response=await policy.SendDirectActionAsync(new Uri(action.Origin),action.Method,action.Path,body,key,actionId,action.Guarantee=="receiver_idempotent",ct);
                return new("received","OK",Guid.NewGuid(),response.StatusCode,response.Body);
            }
            catch(Exception ex) when(ex is HttpRequestException or OperationCanceledException or UriFormatException)
            {return Fail("outcome_unknown","DIRECT_ACTION_OUTCOME_UNKNOWN");}
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception ex) when(ex is NpgsqlException or IOException or TimeoutException)
        {return Fail("unavailable","DIRECT_ACTION_STORAGE_UNAVAILABLE");}
        finally {if(body is not null)CryptographicOperations.ZeroMemory(body);if(key is not null)CryptographicOperations.ZeroMemory(key);}
    }

    private static async Task SetTenant(NpgsqlConnection connection,NpgsqlTransaction tx,Guid tenant,CancellationToken ct)
    {await using var command=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",connection,tx);command.Parameters.AddWithValue(tenant.ToString());await command.ExecuteNonQueryAsync(ct);}

    internal async Task<DirectActionClaim?> ClaimAsync(Guid tenantId, string workerId, TimeSpan lease, CancellationToken ct)
    {
        if (tenantId == Guid.Empty || string.IsNullOrWhiteSpace(workerId) || workerId.Length > 128 ||
            lease.TotalSeconds is < 1 or > 300 || lease.TotalSeconds != Math.Truncate(lease.TotalSeconds))
            throw new DirectActionDispatchException("DIRECT_ACTION_LEASE_ARGUMENT_INVALID",Guid.NewGuid());
        try
        {
            await using var connection=await database.OpenConnectionAsync(ct);
            await using var transaction=await connection.BeginTransactionAsync(ct);
            await using(var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",connection,transaction))
            {setting.Parameters.AddWithValue(tenantId.ToString());await setting.ExecuteNonQueryAsync(ct);}
            await using var command=new NpgsqlCommand("SELECT action_id,lease_token FROM platform.claim_direct_action($1,$2,$3)",connection,transaction);
            command.Parameters.AddWithValue(tenantId);command.Parameters.AddWithValue(workerId);command.Parameters.AddWithValue((int)lease.TotalSeconds);
            DirectActionClaim? result=null;
            await using(var reader=await command.ExecuteReaderAsync(ct))
            {
                if(await reader.ReadAsync(ct)) result=new(reader.GetGuid(0),reader.GetGuid(1));
                if(await reader.ReadAsync(ct)) throw new DirectActionDispatchException("DIRECT_ACTION_STORAGE_UNAVAILABLE",Guid.NewGuid());
            }
            await transaction.CommitAsync(ct);
            return result;
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception ex) when(ex is NpgsqlException or IOException or TimeoutException)
        {throw new DirectActionDispatchException("DIRECT_ACTION_STORAGE_UNAVAILABLE",Guid.NewGuid());}
    }
}
