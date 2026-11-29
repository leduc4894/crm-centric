using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Platform.Infrastructure.Integration;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class InstallationWorkerOutageTests
{
    private sealed class SafeLog : ILogger
    {
        internal readonly List<string> Messages=[];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> formatter)
        { Assert.Null(error); Messages.Add(formatter(state,error)); }
    }

    [Fact]
    public async Task Worker_pump_resumes_pending_work_after_real_postgres_outage()
    {
        await using var db=new PostgresFixture(stableHostPort:true,durableCommits:true);
        await db.InitializeAsync();
        var tenant=Guid.NewGuid(); var installation=Guid.NewGuid(); var work=Guid.NewGuid();
        var role="worker_"+Guid.NewGuid().ToString("N"); var password=Guid.NewGuid().ToString("N");
        await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
        await using (var administrator=new NpgsqlConnection(db.AdminConnectionString))
        {
            await owner.OpenAsync(); await administrator.OpenAsync();
            await using var context=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
                .UseNpgsql(owner,p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
            await context.Database.MigrateAsync();
            await Execute(administrator,$"CREATE ROLE {PostgresFixture.Quote(role)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS");
            await Execute(administrator,$"GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(role)}");
            await Execute(owner,"SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','correlation')",tenant);
            await Execute(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
            await Execute(owner,"INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)",tenant,installation,Guid.NewGuid(),Guid.NewGuid());
            await Execute(owner,"INSERT INTO platform.installation_work(tenant_id,id,installation_id) VALUES($1,$2,$3)",tenant,work,installation);
            await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,role,db.ApplicationRole,default);
            await Execute(owner,$"GRANT EXECUTE ON FUNCTION platform.claim_installation_schema_work(uuid),platform.expire_installation_schema_work(uuid) TO {PostgresFixture.Quote(role)}");
        }
        var connection=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=role,Password=password,Pooling=false,Timeout=2 }.ConnectionString;
        await using var source=NpgsqlDataSource.Create(connection);
        var processed=new List<Guid>(); var log=new SafeLog();
        Task Handle(Guid selected,Guid item,long token,Guid correlation,CancellationToken ct)
        { Assert.Equal(tenant,selected); Assert.Equal(work,item); Assert.True(token>0); processed.Add(item); return Task.CompletedTask; }
        var pump=new InstallationWorkerPump((cursor,ct) => InstallationWorkerScan.ScanAsync(source,cursor,100,Handle,log,ct),
            (cursor,ct) => InstallationWorkerScan.ScanAsync(source,cursor,100,Handle,log,ct,schemaWork:true),log);
        await db.Container.StopAsync();
        await pump.RunOnceAsync(default);
        Assert.Empty(processed); Assert.Equal(2,log.Messages.Count);
        Assert.All(log.Messages,message => Assert.Contains("INSTALL_WORKER_SCAN_FAILED",message));
        await db.Container.StartAsync();
        await pump.RunOnceAsync(default);
        Assert.Single(processed);
        await pump.RunOnceAsync(default);
        Assert.Single(processed);
    }

    private static async Task<object?> Execute(NpgsqlConnection connection,string sql,params object[] values)
    {
        await using var command=new NpgsqlCommand(sql,connection);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value=value });
        return await command.ExecuteScalarAsync();
    }
}
