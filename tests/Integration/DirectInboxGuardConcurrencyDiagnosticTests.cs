using Npgsql;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectInboxGuardConcurrencyDiagnosticTests() : DefinitionEndpointFixture(durableCommits:true)
{
    [Theory]
    [InlineData(false)]
    public async Task One_hundred_concurrent_guard_reads_complete_without_provider_or_http(bool instrumented)
    {
        var key=Enumerable.Repeat((byte)19,32).ToArray();
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();
            await using var insert=new NpgsqlCommand("INSERT INTO integration.direct_inbox_dedup_authority(singleton,key_version,fingerprint) VALUES(true,1,$1)",owner);
            insert.Parameters.AddWithValue(DirectInboxDedupKey.Fingerprint(key));await insert.ExecuteNonQueryAsync();
        }
        await using var app=NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString){MaxPoolSize=24}.ConnectionString);
        async Task<byte[]?> Key(CancellationToken ct){await Task.Yield();ct.ThrowIfCancellationRequested();return key.ToArray();}
        var connection=Guid.NewGuid();
        var real=new DirectInboxDedupGuard(app,Key);var diagnostic=new DiagnosticDedupGuard(app,Key);
        DirectInboxPhaseTrace.Reset();using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var start=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<DirectInboxDedupResult> Send(){await start.Task;return instrumented?await diagnostic.ComputeAsync(tenant,connection,"urn:synthetic","synthetic",deadline.Token):await real.ComputeAsync(tenant,connection,"urn:synthetic","synthetic",deadline.Token);}
        var tasks=Enumerable.Range(0,100).Select(_=>Send()).ToArray();start.SetResult();
        DirectInboxDedupResult[] results;
        try { results=await Task.WhenAll(tasks).WaitAsync(deadline.Token); }
        catch(OperationCanceledException) when(deadline.IsCancellationRequested) { throw new Xunit.Sdk.XunitException("deadline: "+DirectInboxPhaseTrace.Snapshot()); }
        Assert.True(results.All(x=>x.Success),$"failures={results.Count(x=>!x.Success)}; phases={DirectInboxPhaseTrace.Snapshot()}");
    }
    [Fact]
    public async Task One_hundred_explicit_connection_read_lifetimes_control()
    {
        var key=Enumerable.Repeat((byte)20,32).ToArray();
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await using var insert=new NpgsqlCommand("INSERT INTO integration.direct_inbox_dedup_authority(singleton,key_version,fingerprint) VALUES(true,1,$1)",owner);insert.Parameters.AddWithValue(DirectInboxDedupKey.Fingerprint(key));await insert.ExecuteNonQueryAsync();}
        await using var app=NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString){MaxPoolSize=24}.ConnectionString);
        DirectInboxPhaseTrace.Reset();using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var start=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Read()
        {
            await start.Task;
            await using var connection=await DirectInboxPhaseTrace.Await("acquire",()=>app.OpenConnectionAsync(deadline.Token).AsTask());
            await using var command=new NpgsqlCommand("SELECT key_version, fingerprint FROM platform.read_direct_inbox_dedup_authority()",connection);
            await using var rows=await DirectInboxPhaseTrace.Await("query",()=>command.ExecuteReaderAsync(deadline.Token));
            if(!await DirectInboxPhaseTrace.Await("read",()=>rows.ReadAsync(deadline.Token)) || rows.GetInt32(0)!=1)return false;
            var fingerprint=rows.GetFieldValue<byte[]>(1);
            if(await DirectInboxPhaseTrace.Await("read",()=>rows.ReadAsync(deadline.Token)))return false;
            await DirectInboxPhaseTrace.Await("reader-dispose",()=>rows.DisposeAsync().AsTask());
            await Task.Yield();return DirectInboxDedupKey.MatchesFingerprint(key,fingerprint);
        }
        var tasks=Enumerable.Range(0,100).Select(_=>Read()).ToArray();start.SetResult();
        bool[] results;
        try{results=await Task.WhenAll(tasks).WaitAsync(deadline.Token);}
        catch(OperationCanceledException) when(deadline.IsCancellationRequested){throw new Xunit.Sdk.XunitException("deadline: "+DirectInboxPhaseTrace.Snapshot());}
        Assert.True(results.All(x=>x),"phases="+DirectInboxPhaseTrace.Snapshot());
    }

}
