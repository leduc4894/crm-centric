using Npgsql;
using Xunit;

namespace Integration;

public sealed class DirectInboxAuthorityFenceTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task Disable_serializes_with_inbox_authority_check_and_application_cannot_call_it()
    {
        var connection = Guid.NewGuid(); var reference = Guid.NewGuid();
        await using var setup = new NpgsqlConnection(db.MigrationConnectionString); await setup.OpenAsync();
        await using (var transaction = await setup.BeginTransactionAsync())
        {
            await SetTenant(setup, transaction);
            foreach (var sql in new[] {
                "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'test','https://example.test','active')",
                "INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,gen_random_uuid(),'test','test','inbound-hmac',decode(repeat('00',32),'hex'),1,'published')",
                "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,'synthetic','active')" })
            {
                await using var c = new NpgsqlCommand(sql, setup, transaction); c.Parameters.AddWithValue(tenant); c.Parameters.AddWithValue(connection); if (sql.Contains("$3")) c.Parameters.AddWithValue(reference); await c.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        await using (var appTx = await app.BeginTransactionAsync())
        {
            await SetTenant(app, appTx);
            await using var denied = Check(app, appTx, tenant, connection, reference, 1);
            var error = await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync()); Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }
        await using var lockOwner = new NpgsqlConnection(db.MigrationConnectionString); await lockOwner.OpenAsync();
        await using var lockTx = await lockOwner.BeginTransactionAsync(); await SetTenant(lockOwner, lockTx);
        await using (var check = Check(lockOwner, lockTx, tenant, connection, reference, 1)) Assert.Equal(true, await check.ExecuteScalarAsync());
        await using var disable = new NpgsqlCommand("UPDATE integration.direct_connections SET state='disabled' WHERE tenant_id=$1 AND id=$2", lockOwner, lockTx);
        disable.Parameters.AddWithValue(tenant); disable.Parameters.AddWithValue(connection); await disable.ExecuteNonQueryAsync();
        await using var waiter = new NpgsqlConnection(db.MigrationConnectionString); await waiter.OpenAsync(); await using var waitTx = await waiter.BeginTransactionAsync(); await SetTenant(waiter, waitTx);
        await using var waiting = Check(waiter, waitTx, tenant, connection, reference, 1);
        var task = waiting.ExecuteScalarAsync();
        // Observe the database lock wait before releasing the disabling transaction.
        var deadline = DateTime.UtcNow.AddSeconds(10); var blocked = false;
        while (DateTime.UtcNow < deadline)
        {
            await using var activity = new NpgsqlCommand("SELECT wait_event_type='Lock' FROM pg_stat_activity WHERE pid=$1", setup);
            activity.Parameters.AddWithValue(waiter.ProcessID);
            blocked = (await activity.ExecuteScalarAsync()) is true;
            if (blocked) break;
            Assert.False(task.IsCompleted);
            await Task.Delay(20);
        }
        Assert.True(blocked, "Authority check never reached the connection lock.");
        await lockTx.CommitAsync();
        Assert.Equal(false, await task.WaitAsync(TimeSpan.FromSeconds(10)));
    }
    private async Task SetTenant(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", connection, transaction); command.Parameters.AddWithValue(tenant.ToString()); await command.ExecuteNonQueryAsync();
    }
    private static NpgsqlCommand Check(NpgsqlConnection c, NpgsqlTransaction tx, Guid tenant, Guid connection, Guid reference, long version)
    {
        var command = new NpgsqlCommand("SELECT integration.lock_direct_inbox_authority($1,$2,$3,$4)", c, tx);
        foreach (var value in new object[] {tenant, connection, reference, version}) command.Parameters.AddWithValue(value);
        return command;
    }
}
