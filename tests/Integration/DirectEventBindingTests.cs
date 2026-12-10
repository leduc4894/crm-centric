using Npgsql;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectEventBindingTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task Binding_is_unique_active_tenant_scoped_and_ambiguous_fails_closed()
    {
        var connection = Guid.NewGuid(); var reference = Guid.NewGuid();
        await Insert(tenant, connection, reference, "key-test");
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString);
        await app.OpenAsync();
        Assert.Equal(tenant, await Lookup(app, connection, "key-test"));
        Assert.Null(await Lookup(app, connection, "wrong-key"));
        var foreignConnection = Guid.NewGuid();
        await Insert(other, foreignConnection, Guid.NewGuid(), "foreign-key");
        Assert.Null(await Lookup(app, connection, "foreign-key"));
        Assert.Null(await Lookup(app, foreignConnection, "key-test"));
        Assert.Equal(other, await Lookup(app, foreignConnection, "foreign-key"));
        await Insert(other, connection, Guid.NewGuid(), "key-test");
        Assert.Null(await Lookup(app, connection, "key-test"));
        await using var denied = new NpgsqlCommand("SELECT count(*) FROM integration.direct_credential_bindings", app);
        await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Resolver_reads_only_bound_inbound_secret_and_rechecks_current_status()
    {
        var id = Guid.NewGuid(); var operation = Guid.NewGuid();
        await Insert(tenant, id, operation, "key-test");
        await using var source = NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var secret = new SyntheticSecret(operation);
        var resolver = new DirectEventPostgresBindingResolver(source, (t, c) =>
        {
            Assert.Equal(tenant, t); Assert.Equal(id, c); return secret;
        });
        var found = await resolver.ResolveAsync(id, "key-test", default);
        Assert.Equal(DirectBindingStatus.Found, found.Status);
        Assert.Equal(tenant, found.TenantId); Assert.Equal(operation, found.CredentialReference);
        Assert.Equal(32, found.Key!.Length);
        Assert.Equal(DirectBindingStatus.NotFound, (await resolver.ResolveAsync(id, "wrong", default)).Status);
        Assert.Equal(1, secret.ReadCount);
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        await using var tx = await owner.BeginTransactionAsync();
        await using var set = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1::text,true)", owner, tx);
        set.Parameters.AddWithValue(tenant); await set.ExecuteNonQueryAsync();
        await using var disable = new NpgsqlCommand("UPDATE integration.direct_connections SET state='disabled' WHERE tenant_id=$1 AND id=$2", owner, tx);
        disable.Parameters.AddWithValue(tenant); disable.Parameters.AddWithValue(id); await disable.ExecuteNonQueryAsync(); await tx.CommitAsync();
        Assert.Equal(DirectBindingStatus.NotFound, (await resolver.ResolveAsync(id, "key-test", default)).Status);
        Assert.Equal(1, secret.ReadCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolver_releases_database_connection_before_awaiting_secret_provider(bool cancel)
    {
        var id=Guid.NewGuid();var operation=Guid.NewGuid();await Insert(tenant,id,operation,"key-test");
        await using var source=NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString){MaxPoolSize=1,Timeout=2}.ConnectionString);
        var secret=new BlockedSecret(operation);var resolver=new DirectEventPostgresBindingResolver(source,(_,_)=>secret);
        using var cancellation=new CancellationTokenSource();var resolving=resolver.ResolveAsync(id,"key-test",cancellation.Token);
        await secret.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await using var connection=await source.OpenConnectionAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await using var query=new NpgsqlCommand("SELECT 1",connection);Assert.Equal(1,await query.ExecuteScalarAsync());
        }
        finally { if(cancel)cancellation.Cancel();else secret.Release.TrySetResult(); }
        if(cancel)await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>resolving);else Assert.Equal(DirectBindingStatus.Found,(await resolving).Status);
    }
    private sealed class BlockedSecret(Guid operation):IDirectOperationSecretStore
    {
        internal readonly TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<SecretResult> ReadAsync(Guid id,CancellationToken ct)
        {Assert.Equal(operation,id);Entered.TrySetResult();await Release.Task.WaitAsync(ct);return new(SecretStatus.Success,"OK",Guid.NewGuid(),new byte[32],operation,1);}
        public Task<SecretResult> CreateAsync(Guid id,ReadOnlyMemory<byte> value,CancellationToken ct)=>throw new NotSupportedException();
    }

    private sealed class SyntheticSecret(Guid expected) : IDirectOperationSecretStore
    {
        public int ReadCount { get; private set; }
        public Task<SecretResult> ReadAsync(Guid operation, CancellationToken ct)
        {
            Assert.Equal(expected, operation); ReadCount++;
            return Task.FromResult(new SecretResult(SecretStatus.Success, "OK", Guid.NewGuid(), new byte[32], operation, 1));
        }
        public Task<SecretResult> CreateAsync(Guid operation, ReadOnlyMemory<byte> value, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Revoked_and_rotated_key_is_immediately_fenced()
    {
        var id = Guid.NewGuid(); var first = Guid.NewGuid(); var second = Guid.NewGuid();
        await Insert(tenant, id, first, "old-key");
        await using var source = NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var secret = new SyntheticSecret(second);
        var resolver = new DirectEventPostgresBindingResolver(source, (_, _) => secret);
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        await using var tx = await owner.BeginTransactionAsync();
        foreach (var sql in new[] {
            "SELECT set_config('crm.tenant_id',$1::text,true)",
            "UPDATE integration.direct_credential_bindings SET status='revoked' WHERE tenant_id=$1 AND connection_id=$2 AND slot='inbound-hmac'",
            "INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,gen_random_uuid(),'test','test','inbound-hmac',decode(repeat('00',32),'hex'),1,'published')",
            "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',2,$3,'new-key','active')" })
        {
            await using var cmd = new NpgsqlCommand(sql, owner, tx); cmd.Parameters.AddWithValue(tenant);
            if (sql.Contains("$2")) cmd.Parameters.AddWithValue(id);
            if (sql.Contains("$3")) cmd.Parameters.AddWithValue(second);
            await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
        Assert.Equal(DirectBindingStatus.NotFound, (await resolver.ResolveAsync(id, "old-key", default)).Status);
        Assert.Equal(DirectBindingStatus.Found, (await resolver.ResolveAsync(id, "new-key", default)).Status);
        Assert.Equal(1, secret.ReadCount);
    }

    [Fact]
    public async Task Lookup_has_partial_index_and_bounded_ambiguity_scan()
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        await using var index = new NpgsqlCommand("SELECT indexdef FROM pg_indexes WHERE schemaname='integration' AND indexname='direct_inbound_lookup_idx'", owner);
        var definition = Assert.IsType<string>(await index.ExecuteScalarAsync());
        Assert.Contains("connection_id, public_key_id", definition, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("inbound-hmac", definition, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("active", definition, StringComparison.OrdinalIgnoreCase);
        await using var function = new NpgsqlCommand("SELECT pg_get_functiondef('platform.lookup_direct_inbound_binding(uuid,text)'::regprocedure)", owner);
        var source = Assert.IsType<string>(await function.ExecuteScalarAsync());
        Assert.Contains("LIMIT 2", source, StringComparison.OrdinalIgnoreCase);
        await using (var setting = new NpgsqlCommand("SET enable_seqscan = off", owner)) await setting.ExecuteNonQueryAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN SELECT tenant_id,reference_id,version FROM integration.direct_credential_bindings WHERE connection_id=$1 AND public_key_id=$2 AND slot='inbound-hmac' AND status='active' LIMIT 2", owner);
        explain.Parameters.AddWithValue(Guid.NewGuid()); explain.Parameters.AddWithValue("synthetic-key");
        await using var rows = await explain.ExecuteReaderAsync(); var plan = new System.Text.StringBuilder();
        while (await rows.ReadAsync()) plan.AppendLine(rows.GetString(0));
        Assert.Contains("direct_inbound_lookup_idx", plan.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Role_validation_rejects_public_lookup_access()
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        await using var grant = new NpgsqlCommand("GRANT EXECUTE ON FUNCTION platform.lookup_direct_inbound_binding(uuid,text) TO PUBLIC", owner);
        await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, CancellationToken.None, requireContactSchema: true));
    }

    private async Task Insert(Guid tenantId, Guid connectionId, Guid reference, string key)
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        await using var tx = await owner.BeginTransactionAsync();
        foreach (var sql in new[] {
            "SELECT set_config('crm.tenant_id',$1::text,true)",
            "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'test','https://example.test','active')",
            "INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,gen_random_uuid(),'test','test','inbound-hmac',decode(repeat('00',32),'hex'),1,'published')",
            "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,$4,'active')" })
        {
            await using var command = new NpgsqlCommand(sql, owner, tx);
            command.Parameters.AddWithValue(tenantId);
            if (sql.Contains("$2")) command.Parameters.AddWithValue(connectionId);
            if (sql.Contains("$3")) command.Parameters.AddWithValue(reference);
            if (sql.Contains("$4")) command.Parameters.AddWithValue(key);
            await command.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }
    private static async Task<Guid?> Lookup(NpgsqlConnection connection, Guid id, string key)
    {
        await using var command = new NpgsqlCommand("SELECT tenant_id FROM platform.lookup_direct_inbound_binding($1,$2)", connection);
        command.Parameters.AddWithValue(id); command.Parameters.AddWithValue(key);
        var value = await command.ExecuteScalarAsync();
        return value is Guid result ? result : null;
    }
}
