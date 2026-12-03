using Npgsql;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectInboxDedupGuardTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task Fingerprint_is_explicitly_provisioned_and_missing_or_changed_key_fails_closed()
    {
        var provisioned = Enumerable.Repeat((byte)13, 32).ToArray();
        var candidate = provisioned.ToArray();
        await using var source = NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var gate = new DirectInboxDedupGuard(source, _ => Task.FromResult<byte[]?>(candidate.ToArray()));
        var missingRecord = await gate.ComputeAsync(tenant, Guid.NewGuid(), "urn:synthetic", "synthetic-id", default);
        Assert.False(missingRecord.Success); Assert.NotEqual(Guid.Empty, missingRecord.CorrelationId);
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        await using (var insert = new NpgsqlCommand("INSERT INTO integration.direct_inbox_dedup_authority(singleton,key_version,fingerprint) VALUES (true,1,$1)", owner))
        { insert.Parameters.AddWithValue(DirectInboxDedupKey.Fingerprint(provisioned)); await insert.ExecuteNonQueryAsync(); }
        var connection = Guid.NewGuid();
        var first = await gate.ComputeAsync(tenant, connection, "urn:synthetic", "synthetic-id", default);
        Assert.True(first.Success); Assert.NotNull(first.Digest);
        var restarted = new DirectInboxDedupGuard(source, _ => Task.FromResult<byte[]?>(provisioned.ToArray()));
        var duplicate = await restarted.ComputeAsync(tenant, connection, "urn:synthetic", "synthetic-id", default);
        Assert.True(duplicate.Success); Assert.Equal(first.Digest, duplicate.Digest);
        var malformed = await gate.ComputeAsync(tenant, connection, "\ud800", "synthetic-id", default);
        Assert.False(malformed.Success); Assert.NotEqual(Guid.Empty, malformed.CorrelationId);
        candidate = Enumerable.Repeat((byte)14, 32).ToArray();
        var changed = await gate.ComputeAsync(tenant, connection, "urn:synthetic", "synthetic-id", default);
        Assert.False(changed.Success); Assert.Null(changed.Digest);
        var missing = new DirectInboxDedupGuard(source, _ => Task.FromResult<byte[]?>(null));
        Assert.False((await missing.ComputeAsync(tenant, connection, "urn:synthetic", "synthetic-id", default)).Success);
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        await using var overwrite = new NpgsqlCommand("UPDATE integration.direct_inbox_dedup_authority SET fingerprint=$1", app);
        overwrite.Parameters.AddWithValue(DirectInboxDedupKey.Fingerprint(candidate));
        await Assert.ThrowsAsync<PostgresException>(() => overwrite.ExecuteNonQueryAsync());
        await using var ownerRemove = new NpgsqlCommand("DELETE FROM integration.direct_inbox_dedup_authority", owner);
        await Assert.ThrowsAsync<PostgresException>(() => ownerRemove.ExecuteNonQueryAsync());
    }
    [Fact]
    public async Task Concurrent_independent_provisions_cannot_replace_first_authority()
    {
        async Task<bool> Provision(byte marker)
        {
            await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
            await using var insert = new NpgsqlCommand("INSERT INTO integration.direct_inbox_dedup_authority(singleton,key_version,fingerprint) VALUES (true,1,$1)", owner);
            insert.Parameters.AddWithValue(DirectInboxDedupKey.Fingerprint(Enumerable.Repeat(marker, 32).ToArray()));
            try { await insert.ExecuteNonQueryAsync(); return true; }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) { return false; }
        }
        var results = await Task.WhenAll(Provision(21), Provision(22));
        Assert.Single(results, success => success);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Role_validation_rejects_dedup_authority_insert_grants(bool isPublic)
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        var grantee = isPublic ? "PUBLIC" : new NpgsqlCommandBuilder().QuoteIdentifier(db.ApplicationRole);
        var permission = isPublic ? "INSERT" : "INSERT (fingerprint)";
        await using var grant = new NpgsqlCommand($"GRANT {permission} ON integration.direct_inbox_dedup_authority TO {grantee}", owner);
        await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema: true));
    }
    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("cancel")]
    public async Task Provider_wait_never_holds_the_single_application_connection(string outcome)
    {
        var key=Enumerable.Repeat((byte)31,32).ToArray();
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await using var insert=new NpgsqlCommand("INSERT INTO integration.direct_inbox_dedup_authority(singleton,key_version,fingerprint) VALUES(true,1,$1)",owner);insert.Parameters.AddWithValue(DirectInboxDedupKey.Fingerprint(key));await insert.ExecuteNonQueryAsync();}
        await using var app=NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString){MaxPoolSize=1}.ConnectionString);
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation=new CancellationTokenSource();
        async Task<byte[]?> ReadKey(CancellationToken ct)
        {started.TrySetResult();await release.Task.WaitAsync(ct);if(outcome=="failure")throw new IOException("synthetic");return key.ToArray();}
        var guard=new DirectInboxDedupGuard(app,ReadKey);
        var work=guard.ComputeAsync(tenant,Guid.NewGuid(),"urn:synthetic","synthetic",cancellation.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var queryDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await using var connection=await app.OpenConnectionAsync(queryDeadline.Token);
            await using var query=new NpgsqlCommand("SELECT 1",connection);
            Assert.Equal(1,await query.ExecuteScalarAsync(queryDeadline.Token));
        }
        finally
        {
            if(outcome=="cancel")cancellation.Cancel();
            release.TrySetResult();
        }
        if(outcome=="cancel")await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>work);
        else Assert.Equal(outcome=="success",(await work.WaitAsync(TimeSpan.FromSeconds(5))).Success);
    }

}
