using Integration.Fixtures;
using Npgsql;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Secrets;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Integration;

public sealed class DirectSimulatedAppsTests() : DefinitionEndpointFixture(durableCommits: true), IAsyncLifetime
{
    private readonly string worker = "simulated_" + Guid.NewGuid().ToString("N");
    private readonly string password = Guid.NewGuid().ToString("N");

    async Task IAsyncLifetime.InitializeAsync()
    {
        await base.InitializeAsync();
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        {
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin, $"CREATE ROLE {PostgresFixture.Quote(worker)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(worker)}");
        }
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        await PostgresFixture.ExecuteAsync(owner, $"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(worker)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(worker)}");
    }

    [Fact] public Task IndependentLmsReceivesAuthorizedActionOnce() => SendToLms(false);
    [Fact] public Task PermanentLmsLostAckRetriesSameActionOnce() => SendToLms(true);

    [Fact] public Task FiniteLmsLostAckRemainsUnknown() => SendToLms(true,false);

    private async Task SendToLms(bool dropFirstAck,bool permanent=true)
    {
        await using var server = new SimulatedLmsProcessFixture(dropFirstAck); await server.StartAsync();
        var fixture = new DirectActionTransitFixture(); await fixture.InitializeAsync();
        try
        {
            var connection = Guid.NewGuid(); var reference = Guid.NewGuid();
            await using (var c = new NpgsqlConnection(db.MigrationConnectionString))
            {
                await c.OpenAsync(); await using var tx = await c.BeginTransactionAsync();
                await SetTenant(c, tx, tenant);
                foreach (var sql in new[] {
                    "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://demo.example.net','active')",
                    permanent ? "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,completion_guarantee,permanent_dedup_v1) VALUES($1,$2,1,'POST','/actions/grant','/email','{}','{}','synchronous_effect',true)" : "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,delivery_guarantee,completion_guarantee,dedup_retention_seconds) VALUES($1,$2,1,'POST','/actions/grant','/email','{}','{}','receiver_idempotent','synchronous_effect',86400)",
                    "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')" })
                {
                    await using var command = new NpgsqlCommand(sql,c,tx); command.Parameters.AddWithValue(tenant); command.Parameters.AddWithValue(connection);
                    if(sql.Contains("$3")) command.Parameters.AddWithValue(reference); await command.ExecuteNonQueryAsync();
                }
                await using(var scope = new NpgsqlCommand("INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2", c, tx))
                { scope.Parameters.AddWithValue(tenant); scope.Parameters.AddWithValue(worker); await scope.ExecuteNonQueryAsync(); }
                await using(var grant = new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx))
                { grant.Parameters.AddWithValue(tenant); grant.Parameters.AddWithValue(connection); grant.Parameters.AddWithValue(Guid.NewGuid()); await grant.ExecuteNonQueryAsync(); }
                await tx.CommitAsync();
            }
            var transit = new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity); var outbox = new DirectActionOutbox(transit);
            var prepared = await outbox.PrepareAsync(tenant,connection,1,1,Guid.NewGuid(),null,null,"{\"email\":\"person@example.invalid\",\"courseId\":\"course-1\"}"u8.ToArray(),default);
            Assert.True(prepared.Success);
            await using (var c = new NpgsqlConnection(db.MigrationConnectionString))
            { await c.OpenAsync(); await using var tx=await c.BeginTransactionAsync(); await SetTenant(c,tx,tenant); Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status); await tx.CommitAsync(); }
            using var keyReader = await fixture.CreateOutboundReaderAsync(tenant,connection,reference,"fixture-a"u8.ToArray());
            var store = new OpenBaoDirectSecretStore(keyReader,tenant,connection,"outbound-api-key",new SafeLogger());
            var cs = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=worker, Password=password }.ConnectionString;
            await using var source = NpgsqlDataSource.Create(cs);
            await using(var c = await source.OpenConnectionAsync()) await DirectActionWorkerRoleGrants.ValidateSelfAsync(c, default);
            var dispatcher = new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
            var claim=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default); Assert.NotNull(claim);
            var result=await dispatcher.DispatchAsync(tenant,claim.ActionId,claim.LeaseToken,default);
            if(dropFirstAck && !permanent)
            {
                Assert.Equal("outcome_unknown",result.Status);
                await Task.Delay(TimeSpan.FromMilliseconds(1100));
                Assert.Null(await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default));
                Assert.Equal(1,await server.EffectCountAsync());
                var evidence=await server.ProxyEvidenceAsync();Assert.Single(evidence);
                return;
            }
            if(dropFirstAck)
            {
                Assert.Equal("retry_wait",result.Status);
                await Task.Delay(TimeSpan.FromMilliseconds(1100));
                var retry=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(retry);
                Assert.Equal(claim.ActionId,retry.ActionId);
                result=await dispatcher.DispatchAsync(tenant,retry.ActionId,retry.LeaseToken,default);
                var evidence=await server.ProxyEvidenceAsync();
                Assert.Equal(2,evidence.Count); Assert.All(evidence,e=>Assert.Equal(claim.ActionId.ToString("D"),e.Id));
                Assert.Single(evidence.Select(e=>e.Digest).Distinct());
            }
            Assert.Equal("succeeded",result.Status); Assert.Equal(1,await server.EffectCountAsync());
        }
        finally { await fixture.DisposeAsync(); }
    }

    private static async Task SetTenant(NpgsqlConnection c,NpgsqlTransaction tx,Guid t)
    { await using var command = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx); command.Parameters.AddWithValue(t.ToString()); await command.ExecuteNonQueryAsync(); }

    private sealed class SafeLogger : ILogger<OpenBaoDirectSecretStore>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => false;
        public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> formatter) { }
    }
}
