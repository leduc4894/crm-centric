using Integration.Fixtures;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectActionWorkerTenantTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task WorkerRejectsBroadRole()
    {
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString);
        await app.OpenAsync();
        var exception=await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectActionWorkerRoleGrants.ValidateSelfAsync(app,CancellationToken.None));
        Assert.Equal("DIRECT_ACTION_WORKER_ROLE_INVALID",exception.Message);
    }
    [Fact]
    public async Task WorkerAcceptsRestrictedRoleAndRejectsTableGrant()
    {
        var login="action_role_"+Guid.NewGuid().ToString("N"); var password=Guid.NewGuid().ToString("N");
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();
            await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(login)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(login)}");
        }
        var cs=new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString;
        await using var worker=new NpgsqlConnection(cs);await worker.OpenAsync();
        await DirectActionWorkerRoleGrants.ValidateSelfAsync(worker,CancellationToken.None);
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"GRANT EXECUTE ON FUNCTION pg_catalog.pg_read_file(text) TO {PostgresFixture.Quote(login)}");}
        var fileError=await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectActionWorkerRoleGrants.ValidateSelfAsync(worker,CancellationToken.None));
        Assert.Equal("DIRECT_ACTION_WORKER_ROLE_INVALID",fileError.Message);
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"REVOKE EXECUTE ON FUNCTION pg_catalog.pg_read_file(text) FROM {PostgresFixture.Quote(login)}");}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"CREATE SCHEMA extra_worker_test; CREATE FUNCTION extra_worker_test.escalate() RETURNS integer LANGUAGE sql SECURITY DEFINER AS 'SELECT 1'; GRANT USAGE ON SCHEMA extra_worker_test TO {PostgresFixture.Quote(login)}");}
        var extraError=await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectActionWorkerRoleGrants.ValidateSelfAsync(worker,CancellationToken.None));
        Assert.Equal("DIRECT_ACTION_WORKER_ROLE_INVALID",extraError.Message);
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,"DROP SCHEMA extra_worker_test CASCADE");}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"GRANT SELECT ON integration.direct_action_outbox TO {PostgresFixture.Quote(login)}");}
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectActionWorkerRoleGrants.ValidateSelfAsync(worker,CancellationToken.None));
        Assert.Equal("DIRECT_ACTION_WORKER_ROLE_INVALID",error.Message);
    }
    [Fact]
    public async Task EnumerationUsesAuthenticatedLoginAndIgnoresTenantSetting()
    {
        var login="action_tenants_"+Guid.NewGuid().ToString("N");
        var password=Guid.NewGuid().ToString("N");
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();
            await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(login)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer) TO {PostgresFixture.Quote(login)}");
            await using var tx=await owner.BeginTransactionAsync();
            await using(var scope=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)){scope.Parameters.AddWithValue(tenant.ToString());await scope.ExecuteNonQueryAsync();}
            await using(var grant=new NpgsqlCommand("INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2",owner,tx)){grant.Parameters.AddWithValue(tenant);grant.Parameters.AddWithValue(login);await grant.ExecuteNonQueryAsync();}
            await tx.CommitAsync();
        }
        var cs=new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString;
        await using var worker=new NpgsqlConnection(cs);await worker.OpenAsync();
        await using var transaction=await worker.BeginTransactionAsync();
        await using(var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",worker,transaction)){set.Parameters.AddWithValue(other.ToString());await set.ExecuteNonQueryAsync();}
        await using var cmd=new NpgsqlCommand("SELECT id FROM platform.list_direct_action_worker_tenants(NULL,100)",worker,transaction);
        var ids=new List<Guid>();await using(var reader=await cmd.ExecuteReaderAsync())while(await reader.ReadAsync())ids.Add(reader.GetGuid(0));
        Assert.Equal(new[]{tenant},ids);
        await using var direct=new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_worker_authority",worker,transaction);
        var error=await Assert.ThrowsAsync<PostgresException>(()=>direct.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);
    }
}
