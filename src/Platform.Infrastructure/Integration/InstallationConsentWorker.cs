using System.Data;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Platform.Infrastructure.Integration;

// A transaction holds the actor, trust, installation and result locks through
// re-verification and commit. No external network occurs in this transaction.
internal static class InstallationConsentWorker
{
    internal static async Task<Guid?> RunPageAsync(NpgsqlDataSource source,Guid? after,int limit,ILogger logger,CancellationToken ct)
    {
        if (limit is <1 or >100) throw new ArgumentOutOfRangeException(nameof(limit));
        if (System.Transactions.Transaction.Current is not null)
            throw new BootstrapProcessingException("INSTALL_TRANSACTION_INVALID",Guid.NewGuid(),new InvalidOperationException());
        var tenants=new List<Guid>();
        await using var connection=await source.OpenConnectionAsync(ct);
        await using (var list=new NpgsqlCommand("SELECT tenant_id FROM platform.list_installation_work_tenants(@after,@limit)",connection))
        {
            list.Parameters.AddWithValue("after",NpgsqlDbType.Uuid,(object?)after ?? DBNull.Value); list.Parameters.AddWithValue("limit",limit);
            await using var reader=await list.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) tenants.Add(reader.GetGuid(0));
        }
        foreach (var tenant in tenants)
        {
            ct.ThrowIfCancellationRequested();
            try { await ProcessOneAsync(connection,tenant,ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                var safe=error as BootstrapProcessingException ?? new BootstrapProcessingException("INSTALL_BOOTSTRAP_FAILED",Guid.NewGuid(),error);
                BootstrapFailureLogging.Write(logger,safe);
            }
            ct.ThrowIfCancellationRequested();
            try { await ProcessApprovalOneAsync(connection,tenant,ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                var safe=error as BootstrapProcessingException ?? new BootstrapProcessingException("INSTALL_BOOTSTRAP_FAILED",Guid.NewGuid(),error);
                BootstrapFailureLogging.Write(logger,safe);
            }
        }
        return tenants.Count==0 ? null : tenants[^1];
    }

    internal static async Task<bool> ProcessApprovalOneAsync(NpgsqlConnection connection,Guid tenant,CancellationToken ct)
    {
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await using (var durability=new NpgsqlCommand("SELECT current_setting('fsync')='on' AND current_setting('full_page_writes')='on'",connection,transaction))
            if (await durability.ExecuteScalarAsync(ct) is not true) throw new InvalidDataException("INSTALL_DURABILITY_UNAVAILABLE");
        await using (var synchronous=new NpgsqlCommand("SET LOCAL synchronous_commit=on",connection,transaction))
            await synchronous.ExecuteNonQueryAsync(ct);
        Guid request,installation,correlation; string issuer,subject,hash; long revision; string[] schemas,scopes,origins;
        await using (var peek=new NpgsqlCommand("SELECT * FROM platform.peek_installation_approval_request(@tenant)",connection,transaction))
        {
            peek.Parameters.AddWithValue("tenant",tenant);
            await using var reader=await peek.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return false;
            request=reader.GetGuid(0); installation=reader.GetGuid(1); issuer=reader.GetString(2); subject=reader.GetString(3);
            revision=reader.GetInt64(4); hash=reader.GetString(5); schemas=reader.GetFieldValue<string[]>(6);
            scopes=reader.GetFieldValue<string[]>(7); origins=reader.GetFieldValue<string[]>(8); correlation=reader.GetGuid(9);
        }
        string outcome;
        try
        {
            outcome=await InstallationApprovalStore.ApproveAsync(connection,transaction,tenant,installation,issuer,subject,revision,hash,schemas,scopes,origins,correlation,ct);
        }
        catch (PublisherVerificationException) { outcome="trust_changed"; }
        catch (InvalidDataException) { outcome="conflict"; }
        if (outcome is not ("accepted" or "forbidden" or "not_found" or "stale" or "conflict" or "trust_changed"))
            throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",correlation,new InvalidOperationException());
        await using (var finish=new NpgsqlCommand("SELECT platform.finish_installation_approval_request(@tenant,@request,@result)",connection,transaction))
        {
            finish.Parameters.AddWithValue("tenant",tenant); finish.Parameters.AddWithValue("request",request); finish.Parameters.AddWithValue("result",outcome);
            if (await finish.ExecuteScalarAsync(ct) is not true)
                throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",correlation,new InvalidOperationException());
        }
        try { await transaction.CommitAsync(ct); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",correlation,error); }
        return true;
    }

    internal static async Task<bool> ProcessOneAsync(NpgsqlConnection connection,Guid tenant,CancellationToken ct)
    {
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await using (var durability=new NpgsqlCommand("SELECT current_setting('fsync')='on' AND current_setting('full_page_writes')='on'",connection,transaction))
            if (await durability.ExecuteScalarAsync(ct) is not true) throw new InvalidDataException("INSTALL_DURABILITY_UNAVAILABLE");
        await using (var synchronous=new NpgsqlCommand("SET LOCAL synchronous_commit=on",connection,transaction))
            await synchronous.ExecuteNonQueryAsync(ct);
        Guid request,installation,correlation; string issuer,subject,hash; long revision; string[] origins;
        await using (var peek=new NpgsqlCommand("SELECT * FROM platform.peek_installation_consent_request(@tenant)",connection,transaction))
        {
            peek.Parameters.AddWithValue("tenant",tenant);
            await using var reader=await peek.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return false;
            request=reader.GetGuid(0); installation=reader.GetGuid(1); issuer=reader.GetString(2); subject=reader.GetString(3);
            revision=reader.GetInt64(4); hash=reader.GetString(5); origins=reader.GetFieldValue<string[]>(6); correlation=reader.GetGuid(7);
        }
        string outcome;
        try
        {
            outcome=await InstallationEgressConsentStore.StoreAsync(connection,transaction,tenant,installation,issuer,subject,revision,hash,origins,correlation,ct);
        }
        catch (PublisherVerificationException) { outcome="trust_changed"; }
        catch (InvalidDataException) { outcome="conflict"; }
        if (outcome is not ("accepted" or "forbidden" or "not_found" or "stale" or "conflict" or "trust_changed"))
            throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",correlation,new InvalidOperationException());
        await using (var finish=new NpgsqlCommand("SELECT platform.finish_installation_consent_request(@tenant,@request,@result)",connection,transaction))
        {
            finish.Parameters.AddWithValue("tenant",tenant); finish.Parameters.AddWithValue("request",request); finish.Parameters.AddWithValue("result",outcome);
            if (await finish.ExecuteScalarAsync(ct) is not true)
                throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",correlation,new InvalidOperationException());
        }
        try { await transaction.CommitAsync(ct); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",correlation,error); }
        return true;
    }
}
