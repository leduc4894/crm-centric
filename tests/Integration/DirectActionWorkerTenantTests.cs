using Integration.Fixtures;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;
using Microsoft.Extensions.Logging;
using Platform.Api.Operations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Integration;

public sealed class DirectActionWorkerTenantTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public void WorkerRequiresDatabaseTlsHostnameVerificationAndCa()
    {
        var database=new NpgsqlConnectionStringBuilder {Host="db.example.test",Database="crm",Username="action_worker",SslMode=SslMode.Disable};
        Assert.Throws<InvalidOperationException>(()=>DirectActionWorkerHost.ValidateDatabaseTls(database));
        database.SslMode=SslMode.VerifyFull;
        Assert.Throws<InvalidOperationException>(()=>DirectActionWorkerHost.ValidateDatabaseTls(database));
        database.RootCertificate="/operator/ca.pem";
        DirectActionWorkerHost.ValidateDatabaseTls(database);
    }
    [Fact]
    public void WorkerDisabledByDefault()
    {
        var services=new ServiceCollection();
        DirectActionWorkerRegistration.Add(services,new ConfigurationBuilder().Build());
        Assert.DoesNotContain(services,d=>d.ServiceType==typeof(IHostedService));
        var enabled=new ServiceCollection();
        DirectActionWorkerRegistration.Add(enabled,new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {{"DirectActions:Worker:Enabled","true"}}).Build());
        Assert.Contains(enabled,d=>d.ServiceType==typeof(IHostedService) && d.ImplementationType==typeof(DirectActionWorkerHost));
        Assert.Throws<InvalidOperationException>(()=>DirectActionWorkerRegistration.Add(new ServiceCollection(),new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {{"DirectActions:Worker:Enabled","invalid"}}).Build()));
    }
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
            await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(login)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(login)}");
        }
        var cs=new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString;
        await using var worker=new NpgsqlConnection(cs);await worker.OpenAsync();
        await DirectActionWorkerRoleGrants.ValidateSelfAsync(worker,CancellationToken.None);
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();
            await using(var scope=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)){scope.Parameters.AddWithValue(tenant.ToString());await scope.ExecuteNonQueryAsync();}
            await using(var bind=new NpgsqlCommand("INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2",owner,tx)){bind.Parameters.AddWithValue(tenant);bind.Parameters.AddWithValue(login);await bind.ExecuteNonQueryAsync();}
            await tx.CommitAsync();
        }
        await using(var source=NpgsqlDataSource.Create(cs))
        {
            var log=new CaptureLogger();
            var service=new DirectActionWorker(source,()=>new DirectActionDispatcher(source),log);
            await service.RunOnceAsync(CancellationToken.None);
            Assert.Equal(0,log.WarningCount);
        }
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
            await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(login)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(login)}");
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
    private sealed class CaptureLogger : ILogger<DirectActionWorker>
    {
        internal int WarningCount;
        public IDisposable? BeginScope<TState>(TState state) where TState:notnull => null;
        public bool IsEnabled(LogLevel level)=>true;
        public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> formatter)
        {if(level>=LogLevel.Warning) WarningCount++;}
    }

}

public sealed class DirectActionWorkerBaoReadinessTests : DirectActionTransitFixture
{
    [Fact]
    public async Task WorkerRetainsBaoIdentityAcrossDatabaseConnectionLoss()
    {
        var database=new PostgresFixture();await database.InitializeAsync();
        try
        {
            await DirectActionWorkerHost.VerifyBaoAsync(decryptIdentity,CancellationToken.None);
            await using var broken=new NpgsqlConnection(database.MigrationConnectionString);await broken.OpenAsync();
            await using(var admin=new NpgsqlConnection(database.AdminConnectionString))
            {await admin.OpenAsync();await using var terminate=new NpgsqlCommand("SELECT pg_terminate_backend($1)",admin);terminate.Parameters.AddWithValue(broken.ProcessID);Assert.Equal(true,await terminate.ExecuteScalarAsync());}
            var attempts=0;var failed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recovered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var stop=new CancellationTokenSource();
            async Task Batch(CancellationToken ct)
            {
                await DirectActionWorkerHost.VerifyBaoAsync(decryptIdentity,ct);
                if(Interlocked.Increment(ref attempts)==1)
                {
                    try {await using var query=new NpgsqlCommand("SELECT 1",broken);await query.ExecuteScalarAsync(ct);}
                    catch {failed.TrySetResult();throw;}
                }
                else {await using var c=new NpgsqlConnection(database.MigrationConnectionString);await c.OpenAsync(ct);await using var query=new NpgsqlCommand("SELECT 1",c);Assert.Equal(1,await query.ExecuteScalarAsync(ct));recovered.TrySetResult();}
            }
            var loop=DirectActionWorkerHost.RunBatchLoopAsync(Batch,TimeSpan.FromMilliseconds(50),Microsoft.Extensions.Logging.Abstractions.NullLogger<DirectActionWorkerHost>.Instance,stop.Token);
            try {await failed.Task.WaitAsync(TimeSpan.FromSeconds(15));await recovered.Task.WaitAsync(TimeSpan.FromSeconds(15));}
            finally {stop.Cancel();await loop;}
        }
        finally {await database.DisposeAsync();}
    }
    [Fact]
    public async Task WorkerRetainsAuthenticatedBaoIdentityAcrossSealAndUnseal()
    {
        await DirectActionWorkerHost.VerifyBaoAsync(decryptIdentity,CancellationToken.None);
        await SealForTestAsync();
        var failed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop=new CancellationTokenSource();
        async Task Batch(CancellationToken ct)
        {
            try {await DirectActionWorkerHost.VerifyBaoAsync(decryptIdentity,ct);recovered.TrySetResult();}
            catch {failed.TrySetResult();throw;}
        }
        var loop=DirectActionWorkerHost.RunBatchLoopAsync(Batch,TimeSpan.FromMilliseconds(50),Microsoft.Extensions.Logging.Abstractions.NullLogger<DirectActionWorkerHost>.Instance,stop.Token);
        try
        {
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(15));await bao.UnsealAsync();
            await recovered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally {stop.Cancel();await loop;}
    }
    [Fact]
    public async Task TransitDecryptReadinessFailsClosedWithoutKey()
    {
        var transit=new DirectActionTransit(encryptIdentity,decryptIdentity);
        var plain=System.Text.Encoding.UTF8.GetBytes("crm-action-readiness-v1");
        var encrypted=await transit.EncryptAsync(DirectActionWorkerHost.ProbeTenant,DirectActionWorkerHost.ProbeConnection,DirectActionWorkerHost.ProbeAction,1,plain,CancellationToken.None);
        Assert.True(encrypted.Success);
        await DirectActionWorkerHost.VerifyTransitAsync(transit,encrypted.Ciphertext!,CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectActionWorkerHost.VerifyTransitAsync(transit,"vault:v1:invalid",CancellationToken.None));
    }
    [Fact]
    public async Task HealthyAuthenticatedBaoIsRequiredForPolling()
    {
        await DirectActionWorkerHost.VerifyBaoAsync(decryptIdentity,CancellationToken.None);
        await SealForTestAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectActionWorkerHost.VerifyBaoAsync(decryptIdentity,CancellationToken.None));
    }
}
