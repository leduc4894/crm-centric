using Npgsql;
using Platform.Infrastructure.Secrets;
using System.Security.Cryptography;
using System.Text;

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
    private Func<DateTimeOffset> workerClock = () => DateTimeOffset.UtcNow;
    internal DirectActionDispatcher(NpgsqlDataSource db, DirectActionTransit actionTransit, EndpointPolicy endpointPolicy,
        Func<Guid,Guid,IDirectOperationSecretStore> secretFactory, Func<DateTimeOffset>? clock = null) : this(db)
    { (transit,policy,resolveSecret)=(actionTransit,endpointPolicy,secretFactory); if (clock is not null) workerClock = clock; }

    private sealed record LeasedAction(Guid Connection, int CatalogVersion, string Origin, string Method, string Path, string Ciphertext, byte[] Hash, Guid Credential, string Guarantee);

    internal async Task<DirectActionDispatchResult> DispatchAsync(Guid tenantId, Guid actionId, Guid leaseToken, CancellationToken ct)
    {
        DirectActionDispatchResult Fail(string status,string reason) => new(status,reason,Guid.NewGuid());
        async Task<DirectActionDispatchResult> BeforePermit(string nextState,string reason)
        {
            var correlation=Guid.NewGuid();
            try
            {
                await using var connection=await database.OpenConnectionAsync(ct);
                await using var tx=await connection.BeginTransactionAsync(ct);
                await SetTenant(connection,tx,tenantId,ct);
                await using var cmd=new NpgsqlCommand("SELECT platform.finish_direct_action_before_permit($1,$2,$3,$4,$5)",connection,tx);
                foreach(var v in new object[]{tenantId,actionId,leaseToken,nextState,correlation})cmd.Parameters.AddWithValue(v);
                var saved=(bool?)(await cmd.ExecuteScalarAsync(ct)) ?? false;await tx.CommitAsync(ct);
                return saved ? new(nextState=="pending"?"unavailable":"terminal_failed",reason,correlation) : new("unavailable","DIRECT_ACTION_LEASE_UNAVAILABLE",correlation);
            }
            catch(Exception ex) when(ex is NpgsqlException or IOException or TimeoutException)
            {return new("unavailable","DIRECT_ACTION_STORAGE_UNAVAILABLE",correlation);}
        }
        if (tenantId==Guid.Empty || actionId==Guid.Empty || leaseToken==Guid.Empty || transit is null || policy is null || resolveSecret is null)
            return Fail("unavailable","DIRECT_ACTION_ARGUMENT_INVALID");
        byte[]? key=null,body=null;
        bool permitCommitStarted=false;
        try
        {
            LeasedAction? action;
            byte[]? inputSchema = null, outputSchema = null;
            string? completion = null;
            bool? permanentDedup = null, priorPotentiallySent = null;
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
                if (action is not null)
                {
                    await using var schema = new NpgsqlCommand("SELECT input_schema,output_schema,completion_guarantee FROM platform.read_direct_action_contract($1,$2,$3)",connection,tx);
                    foreach(var v in new[]{tenantId,actionId,leaseToken}) schema.Parameters.AddWithValue(v);
                    await using var reader = await schema.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct)) {inputSchema=Encoding.UTF8.GetBytes(reader.GetString(0));outputSchema=Encoding.UTF8.GetBytes(reader.GetString(1));completion=reader.GetString(2);}
                }
                if (action is not null)
                {
                    await using var attemptContext = new NpgsqlCommand("SELECT permanent_dedup_v1,prior_potentially_sent FROM platform.read_direct_action_attempt_context($1,$2,$3)", connection, tx);
                    foreach(var v in new[]{tenantId,actionId,leaseToken}) attemptContext.Parameters.AddWithValue(v);
                    await using var reader = await attemptContext.ExecuteReaderAsync(ct);
                    if (await reader.ReadAsync(ct)) { permanentDedup=reader.GetBoolean(0); priorPotentiallySent=reader.GetBoolean(1); }
                }
                await tx.CommitAsync(ct);
            }
            if(action is null || inputSchema is null || outputSchema is null || completion is null || permanentDedup is null || priorPotentiallySent is null) return Fail("unavailable","DIRECT_ACTION_LEASE_UNAVAILABLE");
            var secret=await resolveSecret(tenantId,action.Connection).ReadAsync(action.Credential,ct);
            if(secret.Status!=SecretStatus.Success || secret.OperationId!=action.Credential) return await BeforePermit("pending","DIRECT_ACTION_CREDENTIAL_UNAVAILABLE");
            key=secret.Value.ToArray();
            var decoded=await transit.DecryptAsync(tenantId,action.Connection,actionId,action.CatalogVersion,action.Ciphertext,ct);
            if(!decoded.Success || decoded.Plaintext is null) return await BeforePermit("pending","DIRECT_ACTION_PAYLOAD_UNAVAILABLE");
            body=decoded.Plaintext;
            if(!CryptographicOperations.FixedTimeEquals(SHA256.HashData(body),action.Hash)) return await BeforePermit("terminal_failed","DIRECT_ACTION_PAYLOAD_INVALID");
            if (!DirectActionOutcome.Validate(inputSchema,body)) return await BeforePermit("terminal_failed","DIRECT_ACTION_INPUT_INVALID");
            string status;
            Guid? permit = null;
            await using(var connection=await database.OpenConnectionAsync(ct))
            await using(var tx=await connection.BeginTransactionAsync(ct))
            {
                await SetTenant(connection,tx,tenantId,ct);
                await using var command=new NpgsqlCommand(permanentDedup.Value ? "SELECT status,permit_id FROM platform.permit_direct_action_permanent_v1($1,$2,$3)" : "SELECT status,permit_id FROM platform.permit_direct_action($1,$2,$3)",connection,tx);
                foreach(var v in new[]{tenantId,actionId,leaseToken})command.Parameters.AddWithValue(v);
                await using(var reader=await command.ExecuteReaderAsync(ct))
                {status=await reader.ReadAsync(ct) ? reader.GetString(0) : "unavailable"; if(status=="permitted" && !reader.IsDBNull(1)) permit=reader.GetGuid(1);}
                permitCommitStarted = status == "permitted";
                await tx.CommitAsync(ct);
            }
            if(status is "expired" or "fencing_required") return Fail("outcome_unknown","DIRECT_ACTION_OUTCOME_UNKNOWN");
            if(status!="permitted" || permit is null) return Fail(status=="inactive"?"inactive":"unavailable",status=="inactive"?"CONNECTION_INACTIVE":"DIRECT_ACTION_LEASE_UNAVAILABLE");
            DateTimeOffset? latestSocketStart=null;
            if(action.Guarantee=="receiver_idempotent")
            {
                await using var connection=await database.OpenConnectionAsync(ct);
                await using var tx=await connection.BeginTransactionAsync(ct);
                await SetTenant(connection,tx,tenantId,ct);
                await using var context=new NpgsqlCommand("SELECT attempt_count,first_permit,retention_seconds FROM platform.read_direct_action_retry_context($1,$2,$3,$4)",connection,tx);
                foreach(var v in new[]{tenantId,actionId,leaseToken,permit.Value})context.Parameters.AddWithValue(v);
                await using(var reader=await context.ExecuteReaderAsync(ct))
                {
                    if(await reader.ReadAsync(ct)) latestSocketStart=new DateTimeOffset(reader.GetDateTime(1),TimeSpan.Zero).AddSeconds(Math.Min(86400,reader.GetInt32(2))-10);
                }
                await tx.CommitAsync(ct);
                if(!latestSocketStart.HasValue || latestSocketStart<=DateTimeOffset.UtcNow) return Fail("outcome_unknown","DIRECT_ACTION_OUTCOME_UNKNOWN");
            }
            DirectActionHttpResponse? response = null;
            string outcome;
            var retryStatus=-1;
            try
            {
                response=await policy.SendDirectActionAsync(new Uri(action.Origin),action.Method,action.Path,body,key,actionId,(permanentDedup.Value || action.Guarantee=="receiver_idempotent"),ct,latestSocketStart);
                outcome=DirectActionOutcome.Classify(response.StatusCode,completion,outputSchema,response.Body,priorPotentiallySent: priorPotentiallySent.Value);
                if(response.StatusCode==429 || response.StatusCode is >=500 and <=599) retryStatus=response.StatusCode;
            }
            catch(Exception ex) when(ex is HttpRequestException or OperationCanceledException or UriFormatException)
            {
                outcome="outcome_unknown";
                if(ex is HttpRequestException {Message:"DIRECT_ACTION_TIMEOUT"} ||
                    (permanentDedup.Value && ex is HttpRequestException {Message:"DIRECT_ACTION_TRANSPORT_FAILED"})) retryStatus=0;
            }
            var correlation=Guid.NewGuid();
            try
            {
                // Once permit is committed, cancellation must not discard a known local outcome.
                await using var connection=await database.OpenConnectionAsync(CancellationToken.None);
                await using var tx=await connection.BeginTransactionAsync(CancellationToken.None);
                await SetTenant(connection,tx,tenantId,CancellationToken.None);
                if((permanentDedup.Value || action.Guarantee=="receiver_idempotent") && retryStatus>=0)
                {
                    int? count=null,retention=null;DateTimeOffset first=default;
                    await using(var context=new NpgsqlCommand("SELECT attempt_count,first_permit,retention_seconds FROM platform.read_direct_action_retry_context($1,$2,$3,$4)",connection,tx))
                    {
                        foreach(var v in new[]{tenantId,actionId,leaseToken,permit.Value}) context.Parameters.AddWithValue(v);
                        await using var reader=await context.ExecuteReaderAsync(CancellationToken.None);
                        if(await reader.ReadAsync(CancellationToken.None)) {count=checked((int)reader.GetInt64(0));first=new DateTimeOffset(reader.GetDateTime(1),TimeSpan.Zero);retention=reader.GetInt32(2);}
                    }
                    var delay=count.HasValue && retention.HasValue
                        ? permanentDedup.Value
                            ? DirectActionOutcome.PermanentRetryDelay(retryStatus,count.Value,Random.Shared.NextDouble(),response?.RetryAfter)
                            : DirectActionOutcome.RetryDelay(action.Guarantee,retryStatus,count.Value,first,workerClock(),retention.Value,Random.Shared.NextDouble(),response?.RetryAfter)
                        : null;
                    if(delay.HasValue)
                    {
                        await using var retry=new NpgsqlCommand("SELECT platform.retry_direct_action($1,$2,$3,$4,$5,$6)",connection,tx);
                        foreach(var v in new object[]{tenantId,actionId,leaseToken,permit.Value,(int)Math.Ceiling(delay.Value.TotalMilliseconds),correlation}) retry.Parameters.AddWithValue(v);
                        if((string?)(await retry.ExecuteScalarAsync(CancellationToken.None))=="retry_wait")
                        {await tx.CommitAsync(CancellationToken.None);return new("retry_wait","DIRECT_ACTION_RETRY_SCHEDULED",correlation,response?.StatusCode);}
                    }
                }
                await using var command=new NpgsqlCommand("SELECT platform.complete_direct_action($1,$2,$3,$4,$5,$6)",connection,tx);
                foreach(var value in new object[]{tenantId,actionId,leaseToken,permit.Value,outcome,correlation}) command.Parameters.AddWithValue(value);
                var saved=(string?)(await command.ExecuteScalarAsync(CancellationToken.None)) ?? "stale";
                await tx.CommitAsync(CancellationToken.None);
                if(saved!=outcome) return new("outcome_unknown","DIRECT_ACTION_OUTCOME_UNKNOWN",correlation,response?.StatusCode);
                return new(outcome,outcome=="succeeded" ? "OK" : outcome=="terminal_failed" ? "DIRECT_ACTION_TERMINAL_FAILURE" : "DIRECT_ACTION_OUTCOME_UNKNOWN",correlation,response?.StatusCode);
            }
            catch(Exception ex) when(ex is NpgsqlException or IOException or TimeoutException)
            {return new("outcome_unknown","DIRECT_ACTION_OUTCOME_UNKNOWN",correlation,response?.StatusCode);}
            finally {if(response is not null) CryptographicOperations.ZeroMemory(response.Body);}
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested)
        {if (permitCommitStarted) return Fail("outcome_unknown","DIRECT_ACTION_OUTCOME_UNKNOWN"); throw;}
        catch(Exception ex) when(ex is NpgsqlException or IOException or TimeoutException)
        {return permitCommitStarted ? Fail("outcome_unknown","DIRECT_ACTION_OUTCOME_UNKNOWN") : Fail("unavailable","DIRECT_ACTION_STORAGE_UNAVAILABLE");}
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
