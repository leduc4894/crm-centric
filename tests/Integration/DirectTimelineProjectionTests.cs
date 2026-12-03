using System.Net;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectTimelineProjectionTests() : DefinitionEndpointFixture(durableCommits: true, enableDirectConnectionLifecycle: true)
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
        await using var c = await Open();
        await using var ctx = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        var migrator=ctx.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201084000_OutboundObservedExpiry");
        await Seed(c);
        var expired = Guid.NewGuid();
        Assert.Equal("accepted", await Admit(c,expired,1));
        Assert.Equal("accepted", await Admit(c,Guid.NewGuid(),2));
        await Sql(c,"UPDATE integration.direct_event_inbox SET ciphertext=NULL WHERE tenant_id=$1 AND id=$2",tenant,expired);
        var upgrade = await MigratorProcess.RunAsync(db.MigrationConnectionString, db.ApplicationRole);
        Assert.Equal(0, upgrade.ExitCode);
        Assert.Equal(0, await Sql(c,"SELECT integration.backfill_direct_projection($1,1)",tenant));
        Assert.Equal(2L, await Sql(c,$"SELECT count(*) FROM {Work} WHERE tenant_id=$1",tenant));
        Assert.Equal("payload_expired",await Sql(c,$"SELECT state FROM {Work} WHERE tenant_id=$1 AND inbox_id=$2",tenant,expired));
        await Sql(c,"SELECT set_config('crm.tenant_id',$1,false)",other.ToString());
        Assert.Equal(0L,await Sql(c,$"SELECT count(*) FROM {Work} WHERE tenant_id=$1",tenant));
        var denied = await Assert.ThrowsAsync<PostgresException>(() => Sql(c,"SELECT integration.backfill_direct_projection($1,1)",tenant));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
        var rollback = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync("20261201084000_OutboundObservedExpiry"));
        Assert.Equal("DIRECT_PROJECTION_ROLLBACK_UNSAFE",rollback.MessageText);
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
