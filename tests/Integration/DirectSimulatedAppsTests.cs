using Integration.Fixtures;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using Npgsql;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Secrets;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Integration;

public sealed class DirectSimulatedAppsTests() : DefinitionEndpointFixture(durableCommits: true, enableDirectConnectionLifecycle: true), IAsyncLifetime
{
    private readonly string worker = "simulated_" + Guid.NewGuid().ToString("N");
    private readonly string password = Guid.NewGuid().ToString("N");
    private readonly string producer = "sim_producer_" + Guid.NewGuid().ToString("N");
    private readonly string producerPassword = Guid.NewGuid().ToString("N");

    async Task IAsyncLifetime.InitializeAsync()
    {
        await base.InitializeAsync();
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        {
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin, $"CREATE ROLE {PostgresFixture.Quote(worker)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; CREATE ROLE {PostgresFixture.Quote(producer)} LOGIN PASSWORD '{producerPassword}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(worker)},{PostgresFixture.Quote(producer)}");
        }
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        await PostgresFixture.ExecuteAsync(owner,$"""
            CREATE TABLE platform.simulated_action_business(id uuid PRIMARY KEY,tenant_id uuid NOT NULL);
            CREATE FUNCTION platform.simulated_action_business_write(p uuid) RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
            BEGIN
              IF nullif(current_setting('crm.tenant_id',true),'')::uuid IS DISTINCT FROM '{tenant:D}'::uuid THEN RAISE insufficient_privilege; END IF;
              INSERT INTO platform.simulated_action_business(id,tenant_id) VALUES(p,'{tenant:D}'::uuid);
            END $f$;
            REVOKE ALL ON FUNCTION platform.simulated_action_business_write(uuid) FROM PUBLIC;
            GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(producer)};
            GRANT EXECUTE ON FUNCTION platform.simulated_action_business_write(uuid),platform.enqueue_direct_action(uuid,uuid,bigint,integer,uuid,uuid,bytea,text,uuid,bigint) TO {PostgresFixture.Quote(producer)};
            """);
        await PostgresFixture.ExecuteAsync(owner, $"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(worker)}; GRANT EXECUTE ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer),platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.read_direct_action_contract(uuid,uuid,uuid),platform.read_direct_action_attempt_context(uuid,uuid,uuid),platform.permit_direct_action_permanent_v1(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid),platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid),platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid),platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid),platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid),platform.recover_direct_action(uuid,uuid),platform.recover_direct_action_batch(uuid,integer) TO {PostgresFixture.Quote(worker)}");
    }

    [Fact] public Task IndependentLmsReceivesAuthorizedActionOnce() => SendToLms(false);
    [Fact] public Task PermanentLmsLostAckRetriesSameActionOnce() => SendToLms(true);
    [Fact] public Task OldPermittedWorkerResumesAfterReplacementSucceeds() => SendToLms(false,delayedPermit:true);

    [Fact] public Task FiniteLmsLostAckRemainsUnknown() => SendToLms(true,false);
    [Fact] public Task RestoredStaleLmsCannotReportSuccess() => SendToLms(true,true,restore:true);
    [Fact] public Task ForeignTenantCannotInspectOrTrigger() => SendToLms(false,tenantIsolation:true);
    [Fact] public Task RestrictedProducerAtomicallyCommitsIntent() => SendToLms(false,restrictedProducer:true);
    [Fact] public Task CredentialAndPayloadNeverAppearInSecretStoreLogs() => SendToLms(false,verifyLogs:true);
    [Fact] public Task RestrictedProducerRollbackRemovesBusinessAndIntent() => SendToLms(false,restrictedProducer:true,rollbackProducer:true);
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DisabledConnectionOrRevokedCredentialCannotSend(bool revoke) => SendToLms(false,lifecycleFence:revoke ? "revoke" : "disable");
    [Fact] public Task OfflineLmsPreservesIntentAndRecovers() => SendToLms(false,offline:true);
    [Theory]
    [InlineData("invalid")]
    [InlineData("accepted")]
    public Task InvalidOrAcceptedLmsResponseNeverClaimsSuccess(string mode) => SendToLms(false,true,proxyMode:mode);

    [Fact]
    public void ExampleCatalogSchemasRespectCrmSchemaPolicy()
    {
        var root=Path.Combine(ContainerImages.Root,"examples/direct-integration/contracts");
        foreach(var name in new[]{"trading-data.schema.json","lms-grant-input.schema.json","lms-grant-output.schema.json"})
            Assert.True(DirectEventSchemaPolicy.IsValid(File.ReadAllBytes(Path.Combine(root,name)),"/email"),name);
    }

    [Fact]
    public async Task LmsCatalogCreatedByAuthorizedOperator()
    {
        await SendToLms(false);
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await SetTenant(c,tx,tenant);
        await using var command=new NpgsqlCommand("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='connection.action_catalog_created'",c,tx);
        command.Parameters.AddWithValue(tenant);Assert.Equal(1L,await command.ExecuteScalarAsync());
    }

    private async Task SendToLms(bool dropFirstAck,bool permanent=true,bool restore=false,string? proxyMode=null,bool tenantIsolation=false,string? lifecycleFence=null,bool offline=false,bool restrictedProducer=false,bool rollbackProducer=false,bool verifyLogs=false,bool delayedPermit=false)
    {
        await using var server = new SimulatedLmsProcessFixture(dropFirstAck,delayedPermit ? "pass" : proxyMode); await server.StartAsync();
        var fixture = new DirectActionTransitFixture(); await fixture.InitializeAsync();
        try
        {
            using var created=await Send(HttpMethod.Post,"/api/v1/integrations/connections","{\"name\":\"LMS fixture\",\"baseUrl\":\"https://demo.example.net\"}",scope:"integrations.install");
            Assert.Equal(HttpStatusCode.Created,created.StatusCode);
            using var connectionDocument=JsonDocument.Parse(await created.Content.ReadAsStringAsync());
            var connection=connectionDocument.RootElement.GetProperty("id").GetGuid();var reference=Guid.NewGuid();
            var schemaDir=Path.Combine(ContainerImages.Root,"examples/direct-integration/contracts");
            JsonNode Schema(string name)
            {var schema=JsonNode.Parse(File.ReadAllText(Path.Combine(schemaDir,name)))!;schema.AsObject().Remove("$schema");schema.AsObject().Remove("$id");return schema;}
            var catalog=new JsonObject { ["method"]="POST",["path"]="/actions/grant",["schemaVersion"]=1,["emailPointer"]="/email",["inputSchema"]=Schema("lms-grant-input.schema.json"),["outputSchema"]=Schema("lms-grant-output.schema.json") };
            var version=permanent?3:2;
            catalog["deliveryCapability"]=permanent ? new JsonObject { ["mode"]="receiver_permanent_dedup_v1",["completionGuarantee"]="synchronous_effect" } : new JsonObject { ["deliveryGuarantee"]="receiver_idempotent",["dedupRetentionSeconds"]=86400,["completionGuarantee"]="synchronous_effect" };
            using(var saved=await Send(HttpMethod.Put,$"/api/v{version}/integrations/connections/{connection:D}/action-catalog/1",catalog.ToJsonString(),match:["\"v1\""],scope:"integrations.install"))
                Assert.Equal(HttpStatusCode.Created,saved.StatusCode);
            await using (var c = new NpgsqlConnection(db.MigrationConnectionString))
            {
                await c.OpenAsync(); await using var tx = await c.BeginTransactionAsync();await SetTenant(c,tx,tenant);
                await using(var operation=new NpgsqlCommand("INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,gen_random_uuid(),$4,'owner','outbound-api-key',$5,2,'published')",c,tx))
                {operation.Parameters.AddWithValue(tenant);operation.Parameters.AddWithValue(connection);operation.Parameters.AddWithValue(reference);operation.Parameters.AddWithValue(Issuer);operation.Parameters.AddWithValue(new byte[32]);await operation.ExecuteNonQueryAsync();}
                await using(var binding=new NpgsqlCommand("INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,$3,'active')",c,tx))
                {binding.Parameters.AddWithValue(tenant);binding.Parameters.AddWithValue(connection);binding.Parameters.AddWithValue(reference);await binding.ExecuteNonQueryAsync();}
                await using(var scope = new NpgsqlCommand("INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2", c, tx))
                { scope.Parameters.AddWithValue(tenant); scope.Parameters.AddWithValue(worker); await scope.ExecuteNonQueryAsync(); }
                await using(var grant = new NpgsqlCommand("SELECT platform.set_direct_action_grant($1,$2,1,true,$3)",c,tx))
                { grant.Parameters.AddWithValue(tenant); grant.Parameters.AddWithValue(connection); grant.Parameters.AddWithValue(Guid.NewGuid()); await grant.ExecuteNonQueryAsync(); }
                await tx.CommitAsync();
            }
            using(var activated=await Send(HttpMethod.Post,$"/api/v1/integrations/connections/{connection:D}/activate",match:["\"v2\""],scope:"integrations.install"))
                Assert.Equal(HttpStatusCode.OK,activated.StatusCode);
            var transit = new DirectActionTransit(fixture.encryptIdentity,fixture.decryptIdentity); var outbox = new DirectActionOutbox(transit);
            var prepared = await outbox.PrepareAsync(tenant,connection,3,1,Guid.NewGuid(),null,null,"{\"email\":\"person@example.invalid\",\"courseId\":\"course-1\"}"u8.ToArray(),default);
            Assert.True(prepared.Success);
            var producerConnection=new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=producer,Password=producerPassword}.ConnectionString;
            await using (var c = new NpgsqlConnection(producerConnection))
            {
                await c.OpenAsync();
                if(restrictedProducer)
                {await using var denied=new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox",c);var error=await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);}
                await using var tx=await c.BeginTransactionAsync(); await SetTenant(c,tx,tenant);
                await using(var business=new NpgsqlCommand("SELECT platform.simulated_action_business_write($1)",c,tx)){business.Parameters.AddWithValue(Guid.NewGuid());await business.ExecuteNonQueryAsync();}
                Assert.Equal("created",(await outbox.EnqueueAsync(c,tx,prepared.Intent!,default)).Status);
                if(rollbackProducer)await tx.RollbackAsync();else await tx.CommitAsync();
            }
            if(restrictedProducer)
            {
                await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await SetTenant(owner,tx,tenant);
                foreach(var table in new[]{"platform.simulated_action_business","integration.direct_action_outbox"})
                {await using var query=new NpgsqlCommand($"SELECT count(*) FROM {table} WHERE tenant_id=$1",owner,tx);query.Parameters.AddWithValue(tenant);Assert.Equal(rollbackProducer?0L:1L,await query.ExecuteScalarAsync());}
                if(rollbackProducer)return;
            }
            using var keyReader = await fixture.CreateOutboundReaderAsync(tenant,connection,reference,server.Credential);
            var log=new SafeLogger();
            var store = new OpenBaoDirectSecretStore(keyReader,tenant,connection,"outbound-api-key",log);
            if(verifyLogs)
            {
                var invalid=await store.ReadAsync(Guid.Empty,default);Assert.Equal(SecretStatus.Denied,invalid.Status);
                Assert.Contains(log.Messages,message=>message.Contains("SECRET_REFERENCE_INVALID",StringComparison.Ordinal));
            }
            var cs = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=worker, Password=password }.ConnectionString;
            await using var source = NpgsqlDataSource.Create(cs);
            await using(var c = await source.OpenConnectionAsync()) await DirectActionWorkerRoleGrants.ValidateSelfAsync(c, default);
            var dispatcher = new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
            if(tenantIsolation)
            {
                await using(var restricted=await source.OpenConnectionAsync())
                {await using var query=new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox",restricted);var denied=await Assert.ThrowsAsync<PostgresException>(()=>query.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);}
                await using(var restricted=await source.OpenConnectionAsync())
                {await using var tx=await restricted.BeginTransactionAsync();await SetTenant(restricted,tx,other);await using var query=new NpgsqlCommand("SELECT * FROM platform.claim_direct_action($1,'fixture',60)",restricted,tx);query.Parameters.AddWithValue(other);var denied=await Assert.ThrowsAsync<PostgresException>(()=>query.ExecuteNonQueryAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);}
                var forbidden=await Assert.ThrowsAsync<DirectActionDispatchException>(()=>dispatcher.ClaimAsync(other,"fixture",TimeSpan.FromSeconds(60),default));
                Assert.Equal("DIRECT_ACTION_STORAGE_UNAVAILABLE",forbidden.Message);Assert.NotEqual(Guid.Empty,forbidden.CorrelationId);
            }
            if(restore)await server.SnapshotStoreAsync();
            var claim=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default); Assert.NotNull(claim);
            if(delayedPermit)
            {
                var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task Pause(CancellationToken token) { reached.TrySetResult(); await release.Task.WaitAsync(token); }
                var oldDispatcher = new DirectActionDispatcher(source,transit,server.Policy(beforeDial:Pause),(_,_)=>store);
                var oldTask = oldDispatcher.DispatchAsync(tenant,claim.ActionId,claim.LeaseToken,default);
                try
                {
                    await reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
                    {
                        await owner.OpenAsync(); await using var tx=await owner.BeginTransactionAsync(); await SetTenant(owner,tx,tenant);
                        await using var expire=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",owner,tx);
                        expire.Parameters.AddWithValue(tenant);expire.Parameters.AddWithValue(claim.ActionId);await expire.ExecuteNonQueryAsync();await tx.CommitAsync();
                    }
                    await using(var restricted=await source.OpenConnectionAsync())
                    {
                        await using var tx=await restricted.BeginTransactionAsync();await SetTenant(restricted,tx,tenant);
                        await using var recover=new NpgsqlCommand("SELECT platform.recover_direct_action($1,$2)",restricted,tx);
                        recover.Parameters.AddWithValue(tenant);recover.Parameters.AddWithValue(claim.ActionId);
                        Assert.Equal("retry_wait",await recover.ExecuteScalarAsync());await tx.CommitAsync();
                    }
                    await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
                    {
                        await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await SetTenant(owner,tx,tenant);
                        await using var due=new NpgsqlCommand("UPDATE integration.direct_action_outbox SET retry_due=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",owner,tx);
                        due.Parameters.AddWithValue(tenant);due.Parameters.AddWithValue(claim.ActionId);await due.ExecuteNonQueryAsync();await tx.CommitAsync();
                    }
                    var replacement=await dispatcher.ClaimAsync(tenant,"replacement",TimeSpan.FromSeconds(60),default);Assert.NotNull(replacement);
                    Assert.Equal(claim.ActionId,replacement.ActionId);
                    var completed=await dispatcher.DispatchAsync(tenant,replacement.ActionId,replacement.LeaseToken,default);
                    Assert.Equal("succeeded",completed.Status);
                }
                finally { release.TrySetResult(); await oldTask; }
                var oldResult=await oldTask;
                Assert.Equal("outcome_unknown",oldResult.Status);
                Assert.NotEqual(Guid.Empty,oldResult.CorrelationId);
                await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
                {
                    await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await SetTenant(owner,tx,tenant);
                    await using var state=new NpgsqlCommand("SELECT state FROM integration.direct_action_outbox WHERE tenant_id=$1 AND id=$2",owner,tx);
                    state.Parameters.AddWithValue(tenant);state.Parameters.AddWithValue(claim.ActionId);
                    Assert.Equal("succeeded",await state.ExecuteScalarAsync());
                }
                Assert.Equal(1,await server.EffectCountAsync());
                var evidence=await server.ProxyEvidenceAsync();
                Assert.Equal(2,evidence.Count);
                Assert.All(evidence,e=>Assert.Equal(claim.ActionId.ToString("D"),e.Id));
                Assert.Single(evidence.Select(e=>e.Digest).Distinct());
                return;
            }
            if(lifecycleFence is not null)
            {
                await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await SetTenant(owner,tx,tenant);
                var sql=lifecycleFence=="revoke" ? "UPDATE integration.direct_credential_bindings SET status='revoked' WHERE tenant_id=$1 AND connection_id=$2 AND slot='outbound-api-key'" : "UPDATE integration.direct_connections SET state='disabled',version=version+1 WHERE tenant_id=$1 AND id=$2";
                await using var command=new NpgsqlCommand(sql,owner,tx);command.Parameters.AddWithValue(tenant);command.Parameters.AddWithValue(connection);await command.ExecuteNonQueryAsync();await tx.CommitAsync();
            }
            if(offline)await server.StopReceiverAsync();
            var result=await dispatcher.DispatchAsync(tenant,claim.ActionId,claim.LeaseToken,default);
            if(lifecycleFence is not null)
            {
                Assert.Contains(result.Status,new[]{"inactive","unavailable"});Assert.NotEqual(Guid.Empty,result.CorrelationId);Assert.Equal(0,await server.EffectCountAsync());return;
            }
            if(offline)
            {
                Assert.Equal("retry_wait",result.Status);Assert.Equal(0,await server.EffectCountAsync());
                await server.RestartReceiverAsync();await Task.Delay(TimeSpan.FromMilliseconds(1100));
                dispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
                var recovered=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(recovered);Assert.Equal(claim.ActionId,recovered.ActionId);
                result=await dispatcher.DispatchAsync(tenant,recovered.ActionId,recovered.LeaseToken,default);
            }
            if(proxyMode is not null)
            {
                Assert.Equal("outcome_unknown",result.Status);
                Assert.Equal(1,await server.EffectCountAsync());
                return;
            }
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
                if(restore)await server.SnapshotStoreAsync(restore:true);
                await server.RestartReceiverAsync();
                dispatcher=new DirectActionDispatcher(source,transit,server.Policy(),(_,_)=>store);
                await Task.Delay(TimeSpan.FromMilliseconds(1100));
                var retry=await dispatcher.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(retry);
                Assert.Equal(claim.ActionId,retry.ActionId);
                result=await dispatcher.DispatchAsync(tenant,retry.ActionId,retry.LeaseToken,default);
                if(restore)
                {
                    Assert.Contains(result.Status,new[]{"retry_wait","outcome_unknown"});
                    Assert.Equal(0,await server.EffectCountAsync());
                    return;
                }
                var evidence=await server.ProxyEvidenceAsync();
                Assert.Equal(2,evidence.Count); Assert.All(evidence,e=>Assert.Equal(claim.ActionId.ToString("D"),e.Id));
                Assert.Single(evidence.Select(e=>e.Digest).Distinct());
            }
            Assert.Equal("succeeded",result.Status); Assert.Equal(1,await server.EffectCountAsync());
            if(verifyLogs)
            {
                var secret=Encoding.ASCII.GetString(server.Credential);
                Assert.False(log.Messages.Any(message=>message.Contains(secret,StringComparison.Ordinal)),"credential appeared in secret-store logs");
                Assert.False(log.Messages.Any(message=>message.Contains("person@example.invalid",StringComparison.Ordinal)),"payload appeared in secret-store logs");
            }
        }
        finally { await fixture.DisposeAsync(); }
    }

    private static async Task SetTenant(NpgsqlConnection c,NpgsqlTransaction tx,Guid t)
    { await using var command = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx); command.Parameters.AddWithValue(t.ToString()); await command.ExecuteNonQueryAsync(); }

    private sealed class SafeLogger : ILogger<OpenBaoDirectSecretStore>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        internal List<string> Messages { get; } = new();
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> formatter) { Messages.Add(formatter(state,error)); }
    }
}
