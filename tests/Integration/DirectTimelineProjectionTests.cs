using System.Security.Cryptography;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Platform.Api.Operations;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Platform.Infrastructure.Secrets;
using Platform.Infrastructure.Integrations;
using System.Net;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectTimelineProjectionTests() : DefinitionEndpointFixture(durableCommits: true, enableDirectConnectionLifecycle: true, postgresTls: true)
{
    private readonly Guid connection = Guid.NewGuid(), reference = Guid.NewGuid();
    private const string Work = "integration.direct_event_projection_work";

    private async Task<NpgsqlConnection> Open()
    {
        var dbConnection = new NpgsqlConnection(db.MigrationConnectionString);
        await dbConnection.OpenAsync();
        await Sql(dbConnection, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        return dbConnection;
    }

    private static async Task<object?> Sql(NpgsqlConnection c, string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, c);
        foreach (var value in values) command.Parameters.AddWithValue(value);
        return await command.ExecuteScalarAsync();
    }

    private async Task Seed(NpgsqlConnection c)
    {
        await Sql(c, "INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')", tenant, connection);
        await Sql(c, """
            INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state)
            VALUES($1,$2,$3,gen_random_uuid(),'fixture','fixture','inbound-hmac',decode(repeat('00',32),'hex'),1,'published')
            """, tenant, connection, reference);
        await Sql(c, """
            INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status)
            VALUES($1,$2,'inbound-hmac',1,$3,'fixture','active')
            """, tenant, connection, reference);
        await Sql(c, """
            INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema)
            VALUES($1,$2,1,'fixture','test','/email','{"type":"object"}')
            """, tenant, connection);
    }

    private Task<object?> Admit(NpgsqlConnection c, Guid inbox, byte identity) => Sql(c, """
        SELECT status FROM integration.admit_direct_inbox($1,$2,$3,1,$4,$5,$6,1,'vault:v1:synthetic')
        """, tenant, connection, reference, inbox, Enumerable.Repeat(identity,32).ToArray(), new byte[32]);

    [Fact]
    public async Task ExpiredFailedProjectionDoesNotStarvePendingEvent()
    {
        await using var c=await Open();
        await Seed(c);
        var failed=Guid.Parse("00000000-0000-0000-0000-000000000001");
        var healthy=Guid.Parse("00000000-0000-0000-0000-000000000002");
        await Admit(c,failed,1);
        Assert.Equal(failed,await Sql(c,"SELECT inbox_id FROM platform.claim_direct_projection($1,'worker',1)",tenant));
        await Admit(c,healthy,2);
        await Sql(c,$"UPDATE {Work} SET lease_until=clock_timestamp() WHERE tenant_id=$1 AND inbox_id=$2",tenant,failed);
        var claimed=Assert.IsType<Guid>(await Sql(c,"SELECT inbox_id FROM platform.claim_direct_projection($1,'worker',60)",tenant));
        Assert.Equal(healthy,claimed);
    }

    [Fact]
    public async Task HostedProjectionProcessesPersistedTenantWorkWithRestrictedRole()
    {
        await using var c=await Open();
        await Seed(c);
        await using var bao=new DirectInboxTransitFixture();
        await bao.InitializeAsync();
        var transit=new DirectInboxTransit(bao.encryptIdentity,bao.decryptIdentity);
        var inbox=Guid.NewGuid();
        var body=JsonSerializer.SerializeToUtf8Bytes(new {specversion="1.0",id="fixture",source="fixture",type="test",
            time="2026-12-01T10:00:00Z",data=new {email="nobody@example.test"}});
        var cipher=await transit.EncryptAsync(tenant,connection,inbox,body,default);
        Assert.True(cipher.Success);
        Assert.Equal("accepted",await Sql(c,"SELECT status FROM integration.admit_direct_inbox($1,$2,$3,1,$4,$5,$6,1,$7)",
            tenant,connection,reference,inbox,new byte[32],SHA256.HashData(body),cipher.Ciphertext!));
        await Sql(c,"UPDATE integration.direct_connections SET state='disabled' WHERE tenant_id=$1 AND id=$2",tenant,connection);
        var login="projhost_"+Guid.NewGuid().ToString("N");
        var password=Guid.NewGuid().ToString("N");
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {login} LOGIN PASSWORD '{password}'; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {login}");
        }
        await PostgresFixture.ExecuteAsync(c,$"GRANT USAGE ON SCHEMA platform TO {login}; GRANT EXECUTE ON FUNCTION platform.list_direct_worker_tenants(uuid,integer),platform.claim_direct_projection(uuid,text,integer),platform.read_direct_projection(uuid,uuid,uuid),platform.publish_direct_projection(uuid,uuid,uuid,bytea,text,text) TO {login}");
        await using var data=NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString);
        await using(var worker=await data.OpenConnectionAsync()) await DirectProjectionWorkerRoleGrants.ValidateSelfAsync(worker,default);
        await PostgresFixture.ExecuteAsync(c,$"CREATE SCHEMA projection_unrelated; CREATE TABLE projection_unrelated.secret (id integer); GRANT USAGE ON SCHEMA projection_unrelated TO {login}; GRANT SELECT ON projection_unrelated.secret TO {login}");
        await using(var worker=await data.OpenConnectionAsync())
            await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectProjectionWorkerRoleGrants.ValidateSelfAsync(worker,default));
        await PostgresFixture.ExecuteAsync(c,$"REVOKE SELECT ON projection_unrelated.secret FROM {login}; CREATE FUNCTION projection_unrelated.escalate() RETURNS integer LANGUAGE sql SECURITY DEFINER AS 'SELECT 1'");
        await using(var worker=await data.OpenConnectionAsync())
            await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectProjectionWorkerRoleGrants.ValidateSelfAsync(worker,default));
        await PostgresFixture.ExecuteAsync(c,"DROP SCHEMA projection_unrelated CASCADE");
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin,$"GRANT EXECUTE ON FUNCTION pg_catalog.pg_read_file(text) TO {login}"); }
        await using(var worker=await data.OpenConnectionAsync())
            await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectProjectionWorkerRoleGrants.ValidateSelfAsync(worker,default));
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin,$"REVOKE EXECUTE ON FUNCTION pg_catalog.pg_read_file(text) FROM {login}"); }
        await PostgresFixture.ExecuteAsync(c,$"GRANT SELECT ON integration.direct_event_inbox TO {login}");
        await using(var worker=await data.OpenConnectionAsync())
            await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectProjectionWorkerRoleGrants.ValidateSelfAsync(worker,default));
        await PostgresFixture.ExecuteAsync(c,$"REVOKE SELECT ON integration.direct_event_inbox FROM {login}");
        var directory=Directory.CreateTempSubdirectory("projection-host-");
        try
        {
            string Secret(string name,string contents)
            {
                var path=Path.Combine(directory.FullName,name);
                using var file=new FileStream(path,new FileStreamOptions { Mode=FileMode.CreateNew,Access=FileAccess.Write,UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite });
                using var writer=new StreamWriter(file); writer.Write(contents); return path;
            }
            using var admin=bao.bao.CreateOperatorClient();
            var role=await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/inbox-decrypt/role-id");
            using var request=new HttpRequestMessage(HttpMethod.Post,"v1/auth/approle/role/inbox-decrypt/secret-id");
            request.Headers.Add("X-Vault-Wrap-TTL","5m");
            using var wrap=await admin.SendAsync(request); wrap.EnsureSuccessStatusCode();
            var wrapped=await wrap.Content.ReadFromJsonAsync<JsonElement>();
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
                ["ConnectionStrings:Platform"]=new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString){Host="localhost"}.ConnectionString,
                ["DirectEvents:Projection:DatabaseFile"]=Secret("db",new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Host="localhost",Username=login,Password=password,SslMode=SslMode.VerifyFull,RootCertificate=db.TlsAuthorityPath}.ConnectionString),
                ["DirectEvents:Projection:BaoOrigin"]=bao.bao.Address.AbsoluteUri,
                ["DirectEvents:Projection:DecryptRole"]="inbox-decrypt",
                ["DirectEvents:Projection:DecryptRoleIdFile"]=Secret("role",role.GetProperty("data").GetProperty("role_id").GetString()!),
                ["DirectEvents:Projection:DecryptWrapperFile"]=Secret("wrapper",wrapped.GetProperty("wrap_info").GetProperty("token").GetString()!),
                ["DirectEvents:Projection:AuthorityFile"]=Secret("ca",bao.bao.Authority.ExportCertificatePem()),
                ["DirectEvents:Projection:IntervalSeconds"]="1"
            }).Build();
            var capture=new ContactListTests.CaptureProvider();
            using var logs=LoggerFactory.Create(builder=>builder.SetMinimumLevel(LogLevel.Warning).AddProvider(capture));
            await using var host=new DirectProjectionWorkerHost(config,logs);
            await bao.bao.SealAsync();
            await host.StartAsync(default);
            var leaseDeadline=DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow<leaseDeadline && (string?)await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox)!="leased")
                await Task.Delay(250);
            Assert.Equal("leased",await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
            await bao.bao.UnsealAsync();
            // Advance the lease boundary to exercise reclaim without a 60-second wall-clock delay.
            await Sql(c,$"UPDATE {Work} SET lease_until=clock_timestamp() WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox);
            var deadline=DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow<deadline && (string?)await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox)!="review")
                await Task.Delay(250);
            Assert.Equal("review",await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
            Assert.Equal("CONTACT_UNKNOWN",await Sql(c,$"SELECT review_reason FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
            await PostgresFixture.ExecuteAsync(c,$"REVOKE EXECUTE ON FUNCTION platform.list_direct_worker_tenants(uuid,integer) FROM {login}");
            var errorDeadline=DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow<errorDeadline && !capture.Messages.Any(line=>line.Contains("DIRECT_PROJECTION_WORKER_UNAVAILABLE",StringComparison.Ordinal)))
                await Task.Delay(250);
            Assert.Contains(capture.Messages,line=>line.Contains("DIRECT_PROJECTION_WORKER_UNAVAILABLE",StringComparison.Ordinal));
            var second=Guid.NewGuid();
            var secondCipher=await transit.EncryptAsync(tenant,connection,second,body,default);
            Assert.True(secondCipher.Success);
            // The connection was disabled above; seed the already-admitted second event before resuming.
            await Sql(c,"UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2",tenant,connection);
            Assert.Equal("accepted",await Sql(c,"SELECT status FROM integration.admit_direct_inbox($1,$2,$3,1,$4,$5,$6,1,$7)",tenant,connection,reference,second,Enumerable.Repeat((byte)2,32).ToArray(),SHA256.HashData(body),secondCipher.Ciphertext!));
            await Sql(c,"UPDATE integration.direct_connections SET state='disabled' WHERE tenant_id=$1 AND id=$2",tenant,connection);
            await PostgresFixture.ExecuteAsync(c,$"GRANT EXECUTE ON FUNCTION platform.list_direct_worker_tenants(uuid,integer) TO {login}");
            var recoveryDeadline=DateTime.UtcNow.AddSeconds(25);
            while (DateTime.UtcNow<recoveryDeadline && (string?)await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,second)!="review")
                await Task.Delay(250);
            Assert.Equal("review",await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,second));
            await host.StopAsync(default);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("leased")]
    [InlineData("review")]
    public async Task RestrictedRotationInvalidatesProjection(string state)
    {
        await using var setup=await Open();
        await Seed(setup);
        var inbox=Guid.NewGuid();
        await Admit(setup,inbox,1);
        await Sql(setup,$"""
            UPDATE {Work} SET state=$3,lease_token=CASE WHEN $3='leased' THEN gen_random_uuid() END,
                lease_until=CASE WHEN $3='leased' THEN now()+interval '1 minute' END
            WHERE tenant_id=$1 AND inbox_id=$2
            """,tenant,inbox,state);

        var login="rotate_"+Guid.NewGuid().ToString("N");
        var password=Guid.NewGuid().ToString("N");
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {login} LOGIN PASSWORD '{password}'; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {login}");
        }
        await PostgresFixture.ExecuteAsync(setup,$"""
            GRANT USAGE ON SCHEMA integration TO {login};
            GRANT EXECUTE ON FUNCTION integration.rotate_direct_inbox_payload(uuid,uuid,uuid,text,text,uuid) TO {login};
            GRANT SELECT(tenant_id,id,state),UPDATE(state) ON integration.direct_connections TO {login};
            GRANT SELECT(tenant_id,id,connection_id,legal_hold,ciphertext),UPDATE(ciphertext) ON integration.direct_event_inbox TO {login};
            GRANT INSERT,SELECT(tenant_id,correlation_id) ON integration.direct_inbox_rotation_audit TO {login}
            """);
        await using var worker=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.MigrationConnectionString){Username=login,Password=password}.ConnectionString);
        await worker.OpenAsync();
        await Sql(worker,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        Assert.Equal(false,await Sql(worker,$"SELECT has_any_column_privilege(current_user,'{Work}','SELECT,UPDATE')"));
        Assert.Equal(true,await Sql(worker,"SELECT integration.rotate_direct_inbox_payload($1,$2,$3,'vault:v1:synthetic','vault:v2:synthetic',$4)",tenant,inbox,connection,Guid.NewGuid()));
        Assert.Equal("pending",await Sql(setup,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
        Assert.Equal(1L,await Sql(setup,"SELECT count(*) FROM integration.direct_inbox_rotation_audit WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
    }

    [Fact]
    public async Task RollbackWaitsForConcurrentPublication()
    {
        await using var legacy = new PostgresFixture(durableCommits: true);
        await legacy.InitializeAsync();
        async Task<NpgsqlConnection> OpenLegacy()
        {
            var c = new NpgsqlConnection(legacy.MigrationConnectionString);
            await c.OpenAsync();
            await Sql(c, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
            return c;
        }
        await using var publisher=await OpenLegacy();
        await using (var setupContext=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(publisher,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options))
            await setupContext.GetService<IMigrator>().MigrateAsync("20261201086000_DirectProjectionReview");
        await Sql(publisher,"SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','correlation')",tenant);
        await Seed(publisher);
        var inbox=Guid.NewGuid();
        await Admit(publisher,inbox,1);
        await using var migration=await OpenLegacy();
        await using var context=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(migration,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        await using var observer=await OpenLegacy();
        await using var tx=await publisher.BeginTransactionAsync();
        var token=Assert.IsType<Guid>(await Sql(publisher,"SELECT lease_token FROM platform.claim_direct_projection($1,'worker',60)",tenant));
        Assert.Equal(1L,await Sql(publisher,"SELECT count(*) FROM platform.publish_direct_projection($1,$2,$3,sha256(convert_to('vault:v1:synthetic','UTF8')),'2026-12-01T10:00:00Z',NULL)",tenant,inbox,token));

        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var downgrade=context.GetService<IMigrator>().MigrateAsync("20261201085000_DirectTimelineProjection",deadline.Token);
        while(await Sql(observer,"SELECT $1=ANY(pg_blocking_pids($2))",publisher.ProcessID,migration.ProcessID) is not true)
            await Task.Delay(20,deadline.Token);
        await tx.CommitAsync();
        var denied=await Assert.ThrowsAsync<PostgresException>(()=>downgrade);
        Assert.Equal("DIRECT_PROJECTION_ROLLBACK_UNSAFE",denied.MessageText);
        Assert.Equal("EMAIL_INVALID",await Sql(observer,$"SELECT review_reason FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
    }

    [Theory]
    [InlineData("invalid","EMAIL_INVALID")]
    [InlineData("unknown@example.test","CONTACT_UNKNOWN")]
    public Task UnknownOrInvalidEmailRemainsReviewWithoutContactWrite(string email,string expected) =>
        PrepareScenario(email,expected);

    [Fact]
    public Task ExactLookupIgnoresSubstringAndOtherTenant() => PrepareScenario("person@example.test","CONTACT_UNKNOWN");

    [Fact]
    public Task CatalogRevisionUsesAdmissionSnapshot() => PrepareScenario("match@example.test","CANDIDATE_FOUND",replaceCatalog:true);

    [Fact]
    public Task TransitUnavailableLeavesLeaseRecoverable() => PrepareScenario("match@example.test","CANDIDATE_FOUND",outage:true);

    [Fact]
    public async Task NoPayloadOrEmailInLogs()
    {
        const string email="unique-server-log-probe@example.test";
        await PrepareScenario(email,"CONTACT_UNKNOWN");
        await using var c=await Open();
        await Sql(c,"DO $$ BEGIN RAISE LOG 'projection-server-log-positive-control'; END $$");
        var (stdout,stderr)=await db.Container.GetLogsAsync();
        var logs=stdout+stderr;
        Assert.True(logs.Contains("projection-server-log-positive-control",StringComparison.Ordinal));
        Assert.False(logs.Contains(email,StringComparison.Ordinal));
        Assert.False(logs.Contains("projection-sensitive-test-marker",StringComparison.Ordinal));
    }

    private async Task PrepareScenario(string email,string expected,bool replaceCatalog=false,bool outage=false)
    {
        await using var c=await Open();
        await Seed(c);
        await using var bao=new DirectInboxTransitFixture();
        await bao.InitializeAsync();
        var transit=new DirectInboxTransit(bao.encryptIdentity,bao.decryptIdentity);
        var inbox=Guid.NewGuid();
        var candidate=Guid.NewGuid();
        const string marker="projection-sensitive-test-marker";
        var body=JsonSerializer.SerializeToUtf8Bytes(new {specversion="1.0",id="fixture",source="fixture",type="test",
            time="2026-12-01T10:00:00Z",data=new {email, marker}});
        var cipher=await transit.EncryptAsync(tenant,connection,inbox,body,default);
        Assert.True(cipher.Success);
        Assert.Equal("accepted",await Sql(c,"SELECT status FROM integration.admit_direct_inbox($1,$2,$3,1,$4,$5,$6,1,$7)",
            tenant,connection,reference,inbox,new byte[32],SHA256.HashData(body),cipher.Ciphertext!));
        const string insert="INSERT INTO crm.contacts(tenant_id,id,display_name,email) VALUES($1,$2,'fixture',$3)";
        await Sql(c,insert,tenant,candidate,"MATCH@example.test");
        await Sql(c,insert,tenant,Guid.NewGuid(),"otherperson@example.test");
        await Sql(c,"SELECT set_config('crm.tenant_id',$1,false)",other.ToString());
        await Sql(c,insert,other,Guid.NewGuid(),email);
        await Sql(c,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        if(replaceCatalog)
        {
            await Sql(c,"UPDATE integration.direct_event_catalog SET active=false WHERE tenant_id=$1 AND connection_id=$2",tenant,connection);
            await Sql(c,"INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema) VALUES($1,$2,2,'later','later','/later','{}')",tenant,connection);
        }
        const string counts="SELECT jsonb_build_array((SELECT count(*) FROM crm.contacts),(SELECT count(*) FROM outbox.events),(SELECT count(*) FROM audit.entries))::text";
        var before=await Sql(c,counts);
        var login="projection_"+Guid.NewGuid().ToString("N");
        var password=Guid.NewGuid().ToString("N");
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {login} LOGIN PASSWORD '{password}'; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {login}");
        }
        await PostgresFixture.ExecuteAsync(c,$"GRANT USAGE ON SCHEMA platform TO {login}; GRANT EXECUTE ON FUNCTION platform.claim_direct_projection(uuid,text,integer),platform.read_direct_projection(uuid,uuid,uuid),platform.publish_direct_projection(uuid,uuid,uuid,bytea,text,text) TO {login}");
        var capture=new ContactListTests.CaptureProvider();
        using var logging=LoggerFactory.Create(builder=>builder.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        var builder=new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString);
        builder.UseLoggerFactory(logging);
        await using var database=builder.Build();
        await using(var worker=await database.OpenConnectionAsync())
        {
            var denied=await Assert.ThrowsAsync<PostgresException>(()=>Sql(worker,"SELECT * FROM integration.direct_event_inbox"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
        }
        var processor=new Platform.Infrastructure.Integrations.DirectTimelineProjection(database,transit.DecryptAsync);
        Assert.Null(await processor.ClaimAsync(other,"worker",TimeSpan.FromSeconds(60),default));
        var lease=Assert.IsType<ProjectionLease>(await processor.ClaimAsync(tenant,"worker",TimeSpan.FromSeconds(60),default));
        Assert.Equal(inbox,lease.InboxId);
        Assert.Equal("EVENT_REVIEW_LEASE_INVALID",(await processor.PrepareAsync(other,lease,default)).Reason);
        if(outage)
        {
            var timedOut=new Platform.Infrastructure.Integrations.DirectTimelineProjection(database,
                (_,_,_,_,_) => throw new TimeoutException());
            var timeout=await timedOut.PrepareAsync(tenant,lease,default);
            Assert.Equal("EVENT_REVIEW_UNAVAILABLE",timeout.Reason);
            Assert.NotEqual(Guid.Empty,timeout.CorrelationId);
            await bao.bao.SealAsync();
            var fail=await processor.PrepareAsync(tenant,lease,default);
            Assert.Equal("EVENT_REVIEW_UNAVAILABLE",fail.Reason);
            Assert.NotEqual(Guid.Empty,fail.CorrelationId);
            Assert.Equal("leased",await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
            await bao.bao.UnsealAsync();
        }
        var result=await processor.PrepareAsync(tenant,lease,default);
        Assert.Equal(expected,result.Reason);
        Assert.Equal(expected=="CANDIDATE_FOUND"?candidate:null,result.ContactId);
        Assert.Equal(expected=="CANDIDATE_FOUND"?1L:null,result.ContactVersion);
        Assert.Equal("fixture",result.Source);
        Assert.Equal("test",result.Type);
        Assert.Equal("2026-12-01T10:00:00Z",result.OccurredAt);
        Assert.Equal("review",await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
        Assert.Equal(before,await Sql(c,counts));
        Assert.Contains(capture.Messages,line=>line.Contains("publish_direct_projection"));
        foreach(var sensitive in new[]{email,marker,cipher.Ciphertext!})
        {
            Assert.DoesNotContain(capture.Messages,line=>line.Contains(sensitive,StringComparison.Ordinal));
            Assert.DoesNotContain(sensitive,result.ToString());
            var persisted=Assert.IsType<string>(await Sql(c,$"SELECT to_jsonb(p)::text FROM {Work} p WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
            Assert.DoesNotContain(sensitive,persisted);
        }
    }

    [Fact]
    public async Task ExpiredLeaseCannotPublishReview()
    {
        await using var c = await Open();
        await Seed(c);
        var inbox = Guid.NewGuid();
        await Admit(c, inbox, 1);
        var claim = "SELECT lease_token FROM platform.claim_direct_projection($1,'projection',60)";
        var token = Assert.IsType<Guid>(await Sql(c, claim, tenant));
        await Sql(c, $"UPDATE {Work} SET lease_until=clock_timestamp() WHERE tenant_id=$1 AND inbox_id=$2", tenant, inbox);
        var successor = Assert.IsType<Guid>(await Sql(c, claim, tenant));
        Assert.NotEqual(token, successor);
        var read = "SELECT count(*) FROM platform.read_direct_projection($1,$2,$3)";
        Assert.Equal(0L, await Sql(c, read, tenant, inbox, token));
        Assert.Equal(0L, await Sql(c, read, tenant, Guid.NewGuid(), successor));
        Assert.Equal(1L, await Sql(c, read, tenant, inbox, successor));
        const string publish="SELECT count(*) FROM platform.publish_direct_projection($1,$2,$3,sha256(convert_to('vault:v1:synthetic','UTF8')),'2026-12-01T10:00:00Z',NULL)";
        Assert.Equal(0L,await Sql(c,publish,tenant,inbox,token));
        Assert.Equal(1L,await Sql(c,publish,tenant,inbox,successor));
        await Sql(c,"UPDATE integration.direct_event_inbox SET ciphertext='vault:v2:synthetic' WHERE tenant_id=$1 AND id=$2",tenant,inbox);
        Assert.Equal("pending",await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
        Assert.Equal(0L,await Sql(c,$"SELECT count(*) FROM {Work} WHERE tenant_id=$1 AND ciphertext_digest IS NOT NULL",tenant));
        var fresh=Assert.IsType<Guid>(await Sql(c,claim,tenant));
        Assert.Equal(0L,await Sql(c,publish,tenant,inbox,fresh));
    }

    [Fact]
    public async Task AdmissionCreatesProjectionForZeroAndMultipleSubscriptions()
    {
        await using var c = await Open();
        await Seed(c);
        var empty = Guid.NewGuid();
        var subscribed = Guid.NewGuid();
        Assert.Equal("accepted", await Admit(c, empty, 1));
        await Sql(c, """
            INSERT INTO integration.direct_event_subscriptions(tenant_id,connection_id,schema_version,workflow_id,workflow_version)
            SELECT $1,$2,1,gen_random_uuid(),1 FROM generate_series(1,2)
            """, tenant, connection);
        Assert.Equal("accepted", await Admit(c, subscribed, 2));
        Assert.Equal("duplicate", await Admit(c, Guid.NewGuid(), 2));
        foreach (var id in new[] {empty, subscribed})
            Assert.Equal(1L, await Sql(c, $"SELECT count(*) FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2 AND state='pending'", tenant,id));
        Assert.Equal(2L, await Sql(c,"SELECT count(*) FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2", tenant,subscribed));
        await Sql(c, $"ALTER TABLE {Work} ADD CHECK(false) NOT VALID");
        var rejected = Guid.NewGuid();
        await Assert.ThrowsAsync<PostgresException>(() => Admit(c, rejected, 3));
        Assert.Equal(0L,await Sql(c,"SELECT count(*) FROM integration.direct_event_inbox WHERE tenant_id=$1 AND id=$2",tenant,rejected));
        Assert.Equal(0L,await Sql(c,"SELECT count(*) FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2",tenant,rejected));
    }

    [Fact]
    public async Task ProjectionPreventsPayloadPurge()
    {
        await using var c = await Open();
        await Seed(c);
        var inbox = Guid.NewGuid();
        Assert.Equal("accepted", await Admit(c,inbox,1));
        await Sql(c,"UPDATE integration.direct_event_inbox SET delivery_status='completed',terminal_at=now()-interval '31 days' WHERE tenant_id=$1 AND id=$2",tenant,inbox);
        foreach (var state in new[] {"pending","leased","review","attached"})
        {
            await Sql(c,$"""
                UPDATE {Work} SET state=$3,lease_token=CASE WHEN $3='leased' THEN gen_random_uuid() END,
                  lease_until=CASE WHEN $3='leased' THEN now()+interval '1 minute' END WHERE tenant_id=$1 AND inbox_id=$2
                """,tenant,inbox,state);
            Assert.Equal(state=="attached" ? 1 : 0,await Sql(c,"SELECT integration.purge_direct_event_payloads($1,1)",tenant));
        }
    }

    [Fact]
    public async Task BackfillIsIdempotentAndTenantScoped()
    {
        await using var legacy = new PostgresFixture(durableCommits: true);
        await legacy.InitializeAsync();
        await using var c = new NpgsqlConnection(legacy.MigrationConnectionString);
        await c.OpenAsync();
        await using var ctx = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        var migrator=ctx.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201084000_OutboundObservedExpiry");
        foreach (var id in new[] { tenant, other })
            await Sql(c,"SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','correlation')",id);
        await Sql(c,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        await Seed(c);
        var expired = Guid.NewGuid();
        Assert.Equal("accepted", await Admit(c,expired,1));
        Assert.Equal("accepted", await Admit(c,Guid.NewGuid(),2));
        await Sql(c,"UPDATE integration.direct_event_inbox SET ciphertext=NULL WHERE tenant_id=$1 AND id=$2",tenant,expired);
        await migrator.MigrateAsync("20261201085000_DirectTimelineProjection");
        Assert.Equal(0, await Sql(c,"SELECT integration.backfill_direct_projection($1,1)",tenant));
        Assert.Equal(2L, await Sql(c,$"SELECT count(*) FROM {Work} WHERE tenant_id=$1",tenant));
        Assert.Equal("payload_expired",await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,expired));
        await Sql(c,"SELECT set_config('crm.tenant_id',$1,false)",other.ToString());
        Assert.Equal(0L,await Sql(c,$"SELECT count(*) FROM {Work} WHERE tenant_id=$1",tenant));
        var denied = await Assert.ThrowsAsync<PostgresException>(() => Sql(c,"SELECT integration.backfill_direct_projection($1,1)",tenant));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
        var rollback = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync("20261201084000_OutboundObservedExpiry"));
        Assert.Equal("DIRECT_PROJECTION_ROLLBACK_UNSAFE",rollback.MessageText);
        var upgrade = await MigratorProcess.RunAsync(legacy.MigrationConnectionString, legacy.ApplicationRole);
        Assert.Equal(0, upgrade.ExitCode);
        await Sql(c,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        Assert.Equal(2L, await Sql(c,$"SELECT count(*) FROM {Work} WHERE tenant_id=$1",tenant));
        Assert.Equal("payload_expired",await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,expired));
    }

    [Fact]
    public async Task MigratorProcessBackfillsExistingInbox()
    {
        await using var legacy = new PostgresFixture(durableCommits: true);
        await legacy.InitializeAsync();
        await using var c = new NpgsqlConnection(legacy.MigrationConnectionString);
        await c.OpenAsync();
        await using var ctx = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        await ctx.GetService<IMigrator>().MigrateAsync("20261201084000_OutboundObservedExpiry");
        await Sql(c,"SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','correlation')",tenant);
        await Sql(c,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        await Seed(c);
        var inbox = Guid.NewGuid();
        Assert.Equal("accepted", await Admit(c,inbox,1));
        await Sql(c,"UPDATE integration.direct_event_inbox SET ciphertext=NULL WHERE tenant_id=$1 AND id=$2",tenant,inbox);
        var upgrade = await MigratorProcess.RunAsync(legacy.MigrationConnectionString, legacy.ApplicationRole);
        Assert.Equal(0, upgrade.ExitCode);
        Assert.Equal("payload_expired", await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
    }

    [Fact]
    public async Task RetirementAndDisablePreservePendingProjection()
    {
        await using var c = await Open();
        await Seed(c);
        var inbox = Guid.NewGuid();
        Assert.Equal("accepted", await Admit(c,inbox,1));
        await Sql(c,"UPDATE integration.direct_connections SET state='disabled' WHERE tenant_id=$1 AND id=$2",tenant,connection);
        var version = await Sql(c,"SELECT version FROM integration.direct_connections WHERE tenant_id=$1 AND id=$2",tenant,connection);
        using var retired=await Send(HttpMethod.Post,$"/api/v1/integrations/connections/{connection:D}/retire",match:[$"\"v{version}\""],scope:"integrations.install");
        Assert.Equal(HttpStatusCode.OK,retired.StatusCode);
        Assert.Equal("pending",await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox));
    }
}
