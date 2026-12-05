using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectEventAttachmentMigrationTests
{
    [Fact]
    public async Task Rollback_preserves_attached_projection_timeline_and_audit()
    {
        var db = new PostgresFixture(durableCommits: true);
        await db.InitializeAsync();
        try
        {
            await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
            await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
                .UseNpgsql(owner, p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
            var migrator = context.GetService<IMigrator>();
            const string boundary = "20261201086300_DirectEventAttachment";
            await migrator.MigrateAsync(boundary);
            var tenant = Guid.NewGuid(); var connection = Guid.NewGuid(); var inbox = Guid.NewGuid();
            var contact = Guid.NewGuid(); var entry = Guid.NewGuid();
            await using (var tx = await owner.BeginTransactionAsync())
            {
                async Task Execute(string sql, params object[] values)
                {
                    await using var cmd = new NpgsqlCommand(sql, owner, tx);
                    foreach (var value in values) cmd.Parameters.AddWithValue(value);
                    await cmd.ExecuteNonQueryAsync();
                }
                await Execute("INSERT INTO platform.tenants VALUES($1,'A','active',now())", tenant);
                await Execute("SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
                await Execute("INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')", tenant, connection);
                await Execute("INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$5,1,'vault:v1:synthetic',1)", tenant,inbox,connection,new byte[32],new byte[32]);
                await Execute("INSERT INTO crm.contacts(tenant_id,id,display_name,email) VALUES($1,$2,'Fixture','fixture@example.test')",tenant,contact);
                await Execute("INSERT INTO crm.timeline_entries(tenant_id,id,contact_id,inbox_id,entry_kind,source,type,occurred_at,summary) VALUES($1,$2,$3,$4,'external_event','fixture','fixture',now(),convert_to('fixture','UTF8'))",tenant,entry,contact,inbox);
                await Execute("INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id) VALUES(gen_random_uuid(),$1,'fixture','owner','event.attached',$2,'fixture','fixture')",tenant,inbox);
                await Execute("UPDATE integration.direct_event_projection_work SET state='attached' WHERE tenant_id=$1 AND inbox_id=$2",tenant,inbox);
                await tx.CommitAsync();
            }
            var error=await Assert.ThrowsAsync<PostgresException>(()=>migrator.MigrateAsync("20261201086200_DirectEventReviewList"));
            Assert.Equal("P0001",error.SqlState);Assert.Equal("DIRECT_ATTACHMENT_ROLLBACK_UNSAFE",error.MessageText);
            Assert.Contains(boundary,await context.Database.GetAppliedMigrationsAsync());
            await using var verifyTx=await owner.BeginTransactionAsync();
            await using(var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,verifyTx)) { set.Parameters.AddWithValue(tenant.ToString());await set.ExecuteNonQueryAsync(); }
            await using var verify=new NpgsqlCommand("SELECT (SELECT count(*) FROM integration.direct_event_projection_work WHERE tenant_id=$1 AND inbox_id=$2 AND state='attached'),(SELECT count(*) FROM crm.timeline_entries WHERE tenant_id=$1 AND id=$3),(SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='event.attached')",owner,verifyTx);
            verify.Parameters.AddWithValue(tenant);verify.Parameters.AddWithValue(inbox);verify.Parameters.AddWithValue(entry);
            await using var reader=await verify.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal(1L,reader.GetInt64(0));Assert.Equal(1L,reader.GetInt64(1));Assert.Equal(1L,reader.GetInt64(2));
        }
        finally { await db.DisposeAsync(); }
    }
}
