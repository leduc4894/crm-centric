using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;
using Npgsql;
using Platform.Infrastructure.Identity;
using Platform.Infrastructure.Integrations;

namespace Platform.Infrastructure.Secrets;

public sealed record DirectRecoveryPage(int Processed, int Published, int RetryRequired, DirectCleanupCursor? Next);

public sealed record DirectProvisionResult(string State, string Reason, Guid CorrelationId, Guid? OperationId = null);

// The worker datasource is a dedicated least-privilege login; never use the public API login here.
public sealed class DirectCredentialProvisioner(NpgsqlDataSource apiDatabase, NpgsqlDataSource workerDatabase,
    Func<Guid, Guid, string, IDirectOperationSecretStore> resolve, ReadOnlyMemory<byte> fingerprintKey)
{
    private readonly byte[] macKey = fingerprintKey.Length >= 32 ? fingerprintKey.ToArray() : throw new ArgumentException("A 256-bit key is required.");

    public async Task<DirectProvisionResult> TestOutboundAsync(string issuer,string subject,Guid tenant,Guid connection,long version,
        string baseUrl,DirectProbeProfiles profiles,EndpointPolicy transport,string leaseConnectionString,CancellationToken ct)
    {
        var correlation=Guid.NewGuid();
        var target=profiles.Resolve(baseUrl);
        if (target is null) return new("unavailable","DIRECT_CREDENTIAL_TEST_UNAVAILABLE",correlation);
        try
        {
            var initial=await ReadBinding();
            if (initial.Binding is null || initial.Connection?.BaseUrl!=baseUrl)
                return new("unavailable","DIRECT_CREDENTIAL_TEST_UNAVAILABLE",correlation);
            var binding=initial.Binding;
            var stored=await resolve(tenant,connection,"outbound-api-key").ReadAsync(binding.Operation,ct);
            byte[]? credential=null;
            try
            {
                if (stored.Status!=SecretStatus.Success || stored.OperationId!=binding.Operation || stored.Version!=1 ||
                    stored.Value.Length is <1 or >4096 || !Printable(stored.Value.Span))
                    return new("unavailable","DIRECT_CREDENTIAL_TEST_UNAVAILABLE",correlation);
                var digest=Fingerprint(tenant,connection,"outbound-api-key",binding.Request,binding.ActorIssuer,binding.ActorSubject,stored.Value.Span);
                if (!CryptographicOperations.FixedTimeEquals(digest,binding.Fingerprint))
                    return new("failed","DIRECT_CREDENTIAL_FINGERPRINT_MISMATCH",correlation);
                await using var lease=await DirectProbeLease.AcquireAsync(leaseConnectionString,tenant,connection,ct);
                var current=await ReadBinding();
                if (current.Binding is null || current.Binding.Operation!=binding.Operation || current.Connection?.BaseUrl!=baseUrl ||
                    current.Connection.Version!=version || !CryptographicOperations.FixedTimeEquals(current.Binding.Fingerprint,binding.Fingerprint) ||
                    profiles.Resolve(current.Connection.BaseUrl)!=target)
                    return new("unavailable","DIRECT_CREDENTIAL_STALE",correlation);
                await lease.EnsureActiveAsync(ct);
                credential=stored.Value.ToArray();
                await transport.ProbeReadOnlyAsync(target,[target],credential,ct);
                return new("ready","DIRECT_CREDENTIAL_PROBE_READY",correlation);
            }
            finally
            {
                if (credential is not null) CryptographicOperations.ZeroMemory(credential);
                if (MemoryMarshal.TryGetArray(stored.Value,out ArraySegment<byte> bytes) && bytes.Array is not null)
                    CryptographicOperations.ZeroMemory(bytes.Array.AsSpan(bytes.Offset,bytes.Count));
            }
            async Task<(DirectConnection? Connection,DirectCredentialTestBinding? Binding)> ReadBinding()
            {
                await using var db=await apiDatabase.OpenConnectionAsync(ct);
                await using var tx=await VerifiedTenantTransaction.BeginAsync(db,issuer,subject,tenant,ct);
                var current=await DirectConnectionStore.ReadAsync(db,tx,tenant,connection,issuer,subject,ct);
                var found=await DirectCredentialStore.ReadTestAsync(db,tx,tenant,connection,"outbound-api-key",version,issuer,subject,ct);
                await tx.CommitAsync(ct);
                return (current,found);
            }
        }
        catch (UnauthorizedAccessException) { return new("unavailable","DIRECT_CREDENTIAL_FORBIDDEN",correlation); }
        catch (PostgresException ex) when (ex.SqlState=="42501") { return new("unavailable","DIRECT_CREDENTIAL_FORBIDDEN",correlation); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new("failed","DIRECT_PROBE_TIMEOUT",correlation); }
        catch (HttpRequestException) { return new("failed","DIRECT_PROBE_FAILED",correlation); }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException)
        { return new("unavailable","DIRECT_CREDENTIAL_TEST_UNAVAILABLE",correlation); }
    }

    public async Task<DirectProvisionResult> TestInboundAsync(string issuer,string subject,Guid tenant,Guid connection,long version,CancellationToken ct)
    {
        var correlation=Guid.NewGuid();
        try
        {
            var binding=await ReadBinding();
            if (binding is null) return new("unavailable","DIRECT_CREDENTIAL_TEST_UNAVAILABLE",correlation);
            var stored=await resolve(tenant,connection,"inbound-hmac").ReadAsync(binding.Operation,ct);
            try
            {
                if (stored.Status!=SecretStatus.Success || stored.OperationId!=binding.Operation || stored.Version!=1 || stored.Value.Length!=32)
                    return new("unavailable","DIRECT_CREDENTIAL_TEST_UNAVAILABLE",correlation);
                var digest=Fingerprint(tenant,connection,"inbound-hmac",binding.Request,binding.ActorIssuer,binding.ActorSubject,stored.Value.Span);
                if (!CryptographicOperations.FixedTimeEquals(digest,binding.Fingerprint))
                    return new("failed","DIRECT_CREDENTIAL_FINGERPRINT_MISMATCH",correlation);
                var current=await ReadBinding();
                if (current is null || current.Operation!=binding.Operation || !CryptographicOperations.FixedTimeEquals(current.Fingerprint,binding.Fingerprint))
                    return new("unavailable","DIRECT_CREDENTIAL_STALE",correlation);
                var signature=HMACSHA256.HashData(stored.Value.Span,"crm-direct-local-readiness-v1"u8);
                var verified=HMACSHA256.HashData(stored.Value.Span,"crm-direct-local-readiness-v1"u8);
                return CryptographicOperations.FixedTimeEquals(signature,verified)
                    ? new("ready","DIRECT_CREDENTIAL_LOCAL_READY",correlation)
                    : new("failed","DIRECT_CREDENTIAL_TEST_FAILED",correlation);
            }
            finally
            {
                if (MemoryMarshal.TryGetArray(stored.Value,out ArraySegment<byte> bytes) && bytes.Array is not null)
                    CryptographicOperations.ZeroMemory(bytes.Array.AsSpan(bytes.Offset,bytes.Count));
            }
            async Task<DirectCredentialTestBinding?> ReadBinding()
            {
                await using var db=await apiDatabase.OpenConnectionAsync(ct);
                await using var tx=await VerifiedTenantTransaction.BeginAsync(db,issuer,subject,tenant,ct);
                var found=await DirectCredentialStore.ReadTestAsync(db,tx,tenant,connection,"inbound-hmac",version,issuer,subject,ct);
                await tx.CommitAsync(ct);
                return found;
            }
        }
        catch (UnauthorizedAccessException) { return new("unavailable","DIRECT_CREDENTIAL_FORBIDDEN",correlation); }
        catch (PostgresException ex) when (ex.SqlState=="42501") { return new("unavailable","DIRECT_CREDENTIAL_FORBIDDEN",correlation); }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or HttpRequestException or InvalidOperationException)
        { return new("unavailable","DIRECT_CREDENTIAL_TEST_UNAVAILABLE",correlation); }
    }

    public async Task<DirectProvisionResult> SaveAsync(string issuer, string subject, Guid tenant, Guid connection,
        string slot, Guid request, long expectedVersion, ReadOnlyMemory<byte> value, CancellationToken ct)
    {
        var correlation = Guid.NewGuid();
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(subject) || tenant == Guid.Empty || connection == Guid.Empty ||
            request == Guid.Empty || expectedVersion < 1 || (slot != "inbound-hmac" && slot != "outbound-api-key") ||
            (slot == "inbound-hmac" && value.Length != 32) || (slot == "outbound-api-key" && (value.Length < 1 || value.Length > 4096 || !Printable(value.Span))))
            return new("failed", "DIRECT_CREDENTIAL_INVALID", correlation);
        var fingerprint = Fingerprint(tenant, connection, slot, request, issuer, subject, value.Span);
        Guid operation=Guid.Empty;
        var commitPending = false;
        var publicationPending = false;
        try
        {
            await using (var db = await apiDatabase.OpenConnectionAsync(ct))
            await using (var tx = await VerifiedTenantTransaction.BeginAsync(db, issuer, subject, tenant, ct))
            {
                var result = await DirectCredentialStore.ReserveAsync(db, tx, tenant, connection, slot, request,
                    fingerprint, expectedVersion, issuer, subject, correlation.ToString(), ct);
                if (result.OperationId is null) return new(result.Status, Map(result.Status), correlation);
                operation = result.OperationId.Value;
                if (result.Status == "published") return new("published", "OK", correlation, operation);
                if (result.Status == "revoked") return new("revoked", "DIRECT_CREDENTIAL_REVOKED", correlation, operation);
                if (result.Status is not ("reserved" or "retry_required")) return new(result.Status, "DIRECT_CREDENTIAL_UNAVAILABLE", correlation, operation);
                commitPending = true;
                await tx.CommitAsync(CancellationToken.None);
                commitPending = false;
            }
            var fence = Guid.NewGuid();
            var claim = await WorkerCall("SELECT platform.claim_direct_credential($1,$2,$3,$4,$5,$6,$7)", fence, correlation);
            if (claim == "auth_revoked") return new("failed", "DIRECT_CREDENTIAL_AUTH_REVOKED", correlation, operation);
            if (claim == "stale") return new("failed", "DIRECT_CREDENTIAL_STALE", correlation, operation);
            if (claim != "claimed") return await ReadTerminalAsync(tenant,connection,operation,correlation,ct)
                ?? new("retry_required", "DIRECT_CREDENTIAL_RETRY_REQUIRED", correlation, operation);
            try
            {
                var store = resolve(tenant, connection, slot);
                var stored = await store.ReadAsync(operation, ct);
                if (stored.Status == SecretStatus.NotFound)
                {
                    var written = await store.CreateAsync(operation, value, ct);
                    if (written.Status != SecretStatus.Success) return await MarkRetryAsync();
                    stored = await store.ReadAsync(operation, ct);
                }
                if (stored.Status != SecretStatus.Success) return await MarkRetryAsync();
                var actual = Fingerprint(tenant, connection, slot, request, issuer, subject, stored.Value.Span);
                if (stored.OperationId != operation || stored.Version != 1 || !CryptographicOperations.FixedTimeEquals(fingerprint, actual))
                    return await MarkRetryAsync();
            }
            catch (HttpRequestException) { return await MarkRetryAsync(); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return await MarkRetryAsync(); }
            publicationPending=true;
            var publication = await WorkerCall("SELECT platform.publish_direct_credential($1,$2,$3,$4,$5,$6,$7)", fence, correlation.ToString());
            publicationPending=false;
            if (publication == "auth_revoked") return new("failed", "DIRECT_CREDENTIAL_AUTH_REVOKED", correlation, operation);
            if (publication == "stale") return new("failed", "DIRECT_CREDENTIAL_STALE", correlation, operation);
            if (publication != "published") return await ReadTerminalAsync(tenant,connection,operation,correlation,ct)
                ?? new("retry_required", "DIRECT_CREDENTIAL_RETRY_REQUIRED", correlation, operation);
            return new("published", "OK", correlation, operation);

            async Task<DirectProvisionResult> MarkRetryAsync()
            {
                var state = await WorkerCall("SELECT platform.retry_direct_credential($1,$2,$3,$4,$5,$6,$7)", fence, correlation);
                if (state is not ("auth_revoked" or "failed" or "retry_required"))
                    return await ReadTerminalAsync(tenant,connection,operation,correlation,ct)
                        ?? new("unknown","DIRECT_CREDENTIAL_OUTCOME_UNKNOWN",correlation,operation);
                return state switch
                {
                    "auth_revoked" => new("failed", "DIRECT_CREDENTIAL_AUTH_REVOKED", correlation, operation),
                    "failed" => new("failed", "DIRECT_CREDENTIAL_STALE", correlation, operation),
                    "retry_required" => new("retry_required", "DIRECT_CREDENTIAL_STORE_UNAVAILABLE", correlation, operation),
                    _ => new("unknown", "DIRECT_CREDENTIAL_OUTCOME_UNKNOWN", correlation, operation)
                };
            }

            async Task<string?> WorkerCall(string sql, Guid lease, object? audit = null)
            {
                await using var db = await workerDatabase.OpenConnectionAsync(ct);
                await using var tx = await db.BeginTransactionAsync(ct);
                await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", db, tx))
                { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(ct); }
                await using var command = new NpgsqlCommand(sql, db, tx);
                foreach (object item in new object[] { tenant, connection, operation, issuer, subject, lease })
                    command.Parameters.Add(new NpgsqlParameter { Value = item });
                if (audit is not null) command.Parameters.AddWithValue(audit);
                var status = await command.ExecuteScalarAsync(ct) as string;
                await tx.CommitAsync(CancellationToken.None);
                return status;
            }
        }
        catch (UnauthorizedAccessException) { return new("failed", "DIRECT_CREDENTIAL_FORBIDDEN", correlation); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation && ex.MessageText == "DIRECT_CONNECTION_RETIRED")
        { return new("conflict", "DIRECT_CONNECTION_STATE_CONFLICT", correlation); }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            if (commitPending && operation!=Guid.Empty)
                return await DirectCredentialCommitLookup.ReadAsync(apiDatabase,issuer,subject,tenant,connection,operation,correlation,ct)
                    ?? new("unknown","DIRECT_CREDENTIAL_COMMIT_UNKNOWN",correlation);
            if (publicationPending && operation!=Guid.Empty)
            {
                var observed=await DirectCredentialCommitLookup.ReadAsync(apiDatabase,issuer,subject,tenant,connection,operation,correlation,ct);
                if (observed?.State is "published" or "revoked" or "failed") return observed;
                return new("unknown","DIRECT_CREDENTIAL_COMMIT_UNKNOWN",correlation,observed?.OperationId);
            }
            return new("retry_required","DIRECT_CREDENTIAL_UNAVAILABLE",correlation);
        }
    }

    public async Task<DirectRecoveryPage> ReconcilePageAsync(Guid tenant, DirectCleanupCursor? after, int size, CancellationToken ct)
    {
        if (tenant == Guid.Empty || size is < 1 or > 100) throw new ArgumentException("Invalid recovery page.");
        var candidates = new List<DirectCleanupCursor>();
        await using (var db = await workerDatabase.OpenConnectionAsync(ct))
        await using (var tx = await db.BeginTransactionAsync(ct))
        {
            await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", db, tx))
            { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(ct); }
            await using var query = new NpgsqlCommand("SELECT connection_id,operation_id FROM platform.direct_recovery_candidates($1,$2,$3,$4)", db, tx);
            query.Parameters.AddWithValue(tenant);
            query.Parameters.Add(new NpgsqlParameter { NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Uuid,Value=(object?)after?.Connection ?? DBNull.Value });
            query.Parameters.Add(new NpgsqlParameter { NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Uuid,Value=(object?)after?.Operation ?? DBNull.Value });
            query.Parameters.AddWithValue(size);
            await using (var rows = await query.ExecuteReaderAsync(ct)) while (await rows.ReadAsync(ct)) candidates.Add(new(rows.GetGuid(0),rows.GetGuid(1)));
            await tx.CommitAsync(ct);
        }
        var published=0; var retry=0;
        foreach (var candidate in candidates)
        {
            var result=await ReconcileAsync(tenant,candidate.Connection,candidate.Operation,ct);
            if (result.State=="published") published++;
            if (result.State is "retry_required" or "unknown") retry++;
        }
        return new(candidates.Count,published,retry,candidates.Count == size ? candidates[^1] : null);
    }

    public async Task<DirectProvisionResult> ReconcileAsync(Guid tenant, Guid connection, Guid operation, CancellationToken ct)
    {
        var correlation = Guid.NewGuid();
        if (tenant == Guid.Empty || connection == Guid.Empty || operation == Guid.Empty)
            return new("failed", "DIRECT_CREDENTIAL_INVALID", correlation);
        string issuer="", subject="", slot="";
        Guid request=Guid.Empty;
        byte[] expected=Array.Empty<byte>();
        var found=false;
        var publicationPending=false;
        try
        {
            await using (var db = await workerDatabase.OpenConnectionAsync(ct))
            await using (var tx = await db.BeginTransactionAsync(ct))
            {
                await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", db, tx))
                { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(ct); }
                await using var query = new NpgsqlCommand("SELECT actor_issuer,actor_subject,slot,idempotency_key,fingerprint FROM platform.direct_recovery_metadata($1,$2,$3)", db, tx);
                query.Parameters.AddWithValue(tenant); query.Parameters.AddWithValue(connection); query.Parameters.AddWithValue(operation);
                await using (var row = await query.ExecuteReaderAsync(ct))
                {
                    if (await row.ReadAsync(ct))
                    {
                        found=true; issuer=row.GetString(0); subject=row.GetString(1); slot=row.GetString(2); request=row.GetGuid(3); expected=row.GetFieldValue<byte[]>(4);
                    }
                }
                await tx.CommitAsync(ct);
            }
            if (!found) return await ReadTerminalAsync(tenant,connection,operation,correlation,ct)
                ?? new("failed","DIRECT_CREDENTIAL_UNAVAILABLE",correlation,operation);
            var fence = Guid.NewGuid();
            var claim = await WorkerCall("SELECT platform.claim_direct_credential($1,$2,$3,$4,$5,$6,$7)", correlation);
            if (claim == "auth_revoked") return new("failed", "DIRECT_CREDENTIAL_AUTH_REVOKED", correlation, operation);
            if (claim == "stale") return new("failed", "DIRECT_CREDENTIAL_STALE", correlation, operation);
            if (claim != "claimed") return await ReadTerminalAsync(tenant,connection,operation,correlation,ct)
                ?? new("retry_required", "DIRECT_CREDENTIAL_RETRY_REQUIRED", correlation, operation);
            try
            {
                var material = await resolve(tenant, connection, slot).ReadAsync(operation,ct);
                if (material.Status != SecretStatus.Success || material.OperationId != operation || material.Version != 1 ||
                    !CryptographicOperations.FixedTimeEquals(expected,Fingerprint(tenant,connection,slot,request,issuer,subject,material.Value.Span)))
                    return await Retry();
            }
            catch (HttpRequestException) { return await Retry(); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return await Retry(); }
            publicationPending=true;
            var state = await WorkerCall("SELECT platform.publish_direct_credential($1,$2,$3,$4,$5,$6,$7)",correlation.ToString());
            publicationPending=false;
            if (state is not ("published" or "auth_revoked" or "stale"))
                return await ReadTerminalAsync(tenant,connection,operation,correlation,ct)
                    ?? new("retry_required","DIRECT_CREDENTIAL_RETRY_REQUIRED",correlation,operation);
            return state switch
            {
                "published" => new("published","OK",correlation,operation),
                "auth_revoked" => new("failed","DIRECT_CREDENTIAL_AUTH_REVOKED",correlation,operation),
                "stale" => new("failed","DIRECT_CREDENTIAL_STALE",correlation,operation),
                _ => new("retry_required","DIRECT_CREDENTIAL_RETRY_REQUIRED",correlation,operation)
            };

            async Task<DirectProvisionResult> Retry()
            {
                var state = await WorkerCall("SELECT platform.retry_direct_credential($1,$2,$3,$4,$5,$6,$7)",correlation);
                if (state is not ("auth_revoked" or "failed" or "retry_required"))
                    return await ReadTerminalAsync(tenant,connection,operation,correlation,ct)
                        ?? new("unknown","DIRECT_CREDENTIAL_OUTCOME_UNKNOWN",correlation,operation);
                return state switch
                {
                    "auth_revoked" => new("failed","DIRECT_CREDENTIAL_AUTH_REVOKED",correlation,operation),
                    "failed" => new("failed","DIRECT_CREDENTIAL_STALE",correlation,operation),
                    "retry_required" => new("retry_required","DIRECT_CREDENTIAL_STORE_UNAVAILABLE",correlation,operation),
                    _ => new("unknown","DIRECT_CREDENTIAL_OUTCOME_UNKNOWN",correlation,operation)
                };
            }
            async Task<string?> WorkerCall(string sql, object audit)
            {
                await using var db = await workerDatabase.OpenConnectionAsync(ct);
                await using var tx = await db.BeginTransactionAsync(ct);
                await using (var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",db,tx))
                { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(ct); }
                await using var command = new NpgsqlCommand(sql,db,tx);
                foreach (object item in new object[] { tenant,connection,operation,issuer,subject,fence,audit }) command.Parameters.AddWithValue(item);
                var result = await command.ExecuteScalarAsync(ct) as string;
                await tx.CommitAsync(CancellationToken.None);
                return result;
            }
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            if (publicationPending)
                return await TryReadTerminalAsync(tenant,connection,operation,correlation,ct)
                    ?? new("unknown","DIRECT_CREDENTIAL_COMMIT_UNKNOWN",correlation,operation);
            return new("retry_required","DIRECT_CREDENTIAL_UNAVAILABLE",correlation,operation);
        }
    }

    private async Task<DirectProvisionResult?> TryReadTerminalAsync(Guid tenant, Guid connection,
        Guid operation, Guid correlation, CancellationToken ct)
    {
        try { return await ReadTerminalAsync(tenant,connection,operation,correlation,ct); }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException) { return null; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
    }

    private async Task<DirectProvisionResult?> ReadTerminalAsync(Guid tenant, Guid connection,
        Guid operation, Guid correlation, CancellationToken ct)
    {
        await using var db=await workerDatabase.OpenConnectionAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",db,tx))
        { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(ct); }
        await using var command=new NpgsqlCommand("SELECT platform.direct_recovery_terminal($1,$2,$3)",db,tx);
        command.Parameters.AddWithValue(tenant); command.Parameters.AddWithValue(connection); command.Parameters.AddWithValue(operation);
        var state=await command.ExecuteScalarAsync(ct) as string;
        await tx.CommitAsync(ct);
        return state switch
        {
            "published" => new("published","OK",correlation,operation),
            "revoked" => new("revoked","DIRECT_CREDENTIAL_REVOKED",correlation,operation),
            "failed" => new("failed","DIRECT_CREDENTIAL_UNAVAILABLE",correlation,operation),
            _ => null
        };
    }

    private byte[] Fingerprint(Guid tenant, Guid connection, string slot, Guid request, string issuer, string subject, ReadOnlySpan<byte> value)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, macKey);
        foreach (var part in new[] { "direct-credential-v1", tenant.ToString("D"), connection.ToString("D"), slot, request.ToString("D"), issuer, subject })
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            hmac.AppendData(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(bytes.Length)));
            hmac.AppendData(bytes);
        }
        hmac.AppendData(value);
        return hmac.GetHashAndReset();
    }
    private static bool Printable(ReadOnlySpan<byte> value) { foreach (var b in value) if (b < 0x20 || b > 0x7e) return false; return true; }
    private static string Map(string state) => state switch { "not_found" => "DIRECT_CREDENTIAL_NOT_FOUND", "stale" => "VERSION_CONFLICT", "busy" => "DIRECT_CREDENTIAL_BUSY", "conflict" => "DIRECT_CREDENTIAL_CONFLICT", _ => "DIRECT_CREDENTIAL_UNAVAILABLE" };
}
