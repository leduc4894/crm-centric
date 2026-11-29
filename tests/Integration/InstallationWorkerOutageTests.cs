using Integration.Fixtures;
using System.Collections.Concurrent;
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
        internal readonly ConcurrentQueue<string> Messages=new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> formatter)
        { Assert.Null(error); Messages.Enqueue(formatter(state,error)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runtime_rechecks_and_resumes_after_real_postgres_outage(bool pooled)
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
            await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,role,db.ApplicationRole,default);
            await Execute(owner,$"""
                GRANT EXECUTE ON FUNCTION platform.lock_installation_trust(), platform.lock_installation_actor(uuid,uuid),
                platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text),
                platform.bootstrap_sensitive_logging_safe(), platform.issue_installation_bootstrap_capability(uuid,uuid,bigint,text,text,uuid,bytea),
                platform.consume_installation_bootstrap_capability(uuid,uuid,uuid,bigint,text,text,uuid,bytea), platform.get_installation_work_source(uuid,uuid,bigint),
                platform.get_installation_schema_candidate(uuid,uuid,bigint), platform.claim_installation_schema_work(uuid),
                platform.heartbeat_installation_schema_work(uuid,uuid,bigint), platform.fail_installation_schema_work(uuid,uuid,bigint,text),
                platform.expire_installation_schema_work(uuid), platform.issue_installation_schema_permit(uuid,uuid,bigint,text,bytea,text,bigint,uuid,bytea),
                platform.consume_installation_schema_permit(uuid,uuid,uuid,bigint,bytea,uuid,bytea), platform.store_installation_schemas(uuid,uuid,bigint,text,bigint,text[],text[],text[],bytea[]),
                platform.get_installation_schema_correlation(uuid,uuid,bigint) TO {PostgresFixture.Quote(role)}
                """);
        }
        var connection=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=role,Password=password,Pooling=pooled,MinPoolSize=0,MaxPoolSize=3,Timeout=2 }.ConnectionString;
        var log=new SafeLog();
        await using var runtime=new InstallationWorkerRuntime(connection,db.ApplicationRole,log);
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var running=runtime.RunAsync(TimeSpan.FromSeconds(1),cancel.Token);
        async Task WaitFor(Func<bool> predicate)
        {
            while (!predicate()) { if (running.IsCompleted) await running; await Task.Delay(50,cancel.Token); }
        }
        try
        {
            await WaitFor(() => runtime.HasPassedLatestPrivilegeCheck);
            await db.Container.StopAsync();
            await WaitFor(() => log.Messages.Any(message => message.Contains("INSTALL_WORKER_UNAVAILABLE",StringComparison.Ordinal)));
            Assert.False(runtime.HasPassedLatestPrivilegeCheck); Assert.False(running.IsCompleted);
            await db.Container.StartAsync();
            await WaitFor(() => runtime.HasPassedLatestPrivilegeCheck);
            var ownerOptions=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString) { Pooling=false };
            await using var owner=new NpgsqlConnection(ownerOptions.ConnectionString); await owner.OpenAsync();
            await Execute(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
            await Execute(owner,"INSERT INTO platform.installation_work(tenant_id,id,installation_id) VALUES($1,$2,$3)",tenant,work,installation);
            object? state=null;
            while (!Equals(state,"leased"))
            {
                if (running.IsCompleted) await running;
                state=await Execute(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work);
                if (!Equals(state,"leased")) await Task.Delay(50,cancel.Token);
            }
            Assert.DoesNotContain(log.Messages,message => message.Contains(password,StringComparison.Ordinal) || message.Contains(connection,StringComparison.Ordinal));
        }
        finally
        {
            cancel.Cancel();
            try { await running; } catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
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
