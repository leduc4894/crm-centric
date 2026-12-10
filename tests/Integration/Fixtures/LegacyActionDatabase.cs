using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration.Fixtures;

// Fresh database migrated upwards to the exact historical version under test.
internal sealed class LegacyActionDatabase : IAsyncDisposable
{
    internal PostgresFixture Database { get; } = new(durableCommits:true);
    internal NpgsqlConnection Owner { get; private set; } = null!;
    private PlatformDbContext context = null!;
    internal IMigrator Migrator => context.GetService<IMigrator>();
    internal Guid TenantId { get; }=Guid.NewGuid();

    internal async Task StartAsync(string version)
    {
        await Database.InitializeAsync();Owner=new NpgsqlConnection(Database.MigrationConnectionString);await Owner.OpenAsync();
        context=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(Owner,p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        await Migrator.MigrateAsync(version);
    }
    internal async Task<Guid> SeedActionAsync()
    {
        var connection=Guid.NewGuid();var action=Guid.NewGuid();await using var tx=await Owner.BeginTransactionAsync();
        await using(var tenant=new NpgsqlCommand("INSERT INTO platform.tenants VALUES($1,'legacy','active',now())",Owner,tx)){tenant.Parameters.AddWithValue(TenantId);await tenant.ExecuteNonQueryAsync();}
        await using(var setting=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",Owner,tx)){setting.Parameters.AddWithValue(TenantId.ToString());await setting.ExecuteNonQueryAsync();}
        foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'legacy','https://example.test','active')", "INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema) VALUES($1,$2,1,'POST','/receive','/email','{}','{}')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,status) VALUES($1,$2,'outbound-api-key',1,gen_random_uuid(),'active')"})
        {await using var cmd=new NpgsqlCommand(sql,Owner,tx);cmd.Parameters.AddWithValue(TenantId);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();}
        await using(var enqueue=new NpgsqlCommand("SELECT status FROM platform.enqueue_direct_action($1,$2,1,1,$3,$4,$5,'vault:v1:c3ludGhldGlj')",Owner,tx))
        {foreach(var v in new object[]{TenantId,connection,Guid.NewGuid(),action,new byte[32]})enqueue.Parameters.AddWithValue(v);Assert.Equal("created",await enqueue.ExecuteScalarAsync());}
        await tx.CommitAsync();return action;
    }
    public async ValueTask DisposeAsync()
    {if(context is not null)await context.DisposeAsync();if(Owner is not null)await Owner.DisposeAsync();await Database.DisposeAsync();}
}
