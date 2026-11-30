using System.Data;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Platform.Infrastructure.Integration;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class IntegrationReceiverTrustStoreTests : IAsyncLifetime
{
    private readonly PostgresFixture db=new(reloadableDurability:true);
    private NpgsqlConnection owner=null!; private PlatformDbContext context=null!;
    public async Task InitializeAsync()
    {
        await db.InitializeAsync(); owner=new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        context=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        await context.Database.MigrateAsync(); await DatabaseRoleGrants.ApplyAsync(owner,db.ApplicationRole,default);
    }
    public async Task DisposeAsync() { await context.DisposeAsync(); await owner.DisposeAsync(); await db.DisposeAsync(); }
    private static byte[] Snapshot(string status="active")
    {
        var receiver=Guid.NewGuid();
        return JsonSerializer.SerializeToUtf8Bytes(new { receivers=new[] { new { id=receiver,certificateSha256=new string('a',64),status } },bindings=new[] { new { issuer="https://issuer.example/",clientId="module-client",audience="receiver",receiverId=receiver,tenantId=Guid.NewGuid(),installationId=Guid.NewGuid(),generationId=Guid.NewGuid(),scopes=new[] { "demo.read" },status="active" } } });
    }
    private static async Task WaitUntilBlocked(NpgsqlConnection observer,int waiting,int holding)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var query=new NpgsqlCommand("SELECT $1=ANY(pg_blocking_pids($2))",observer);
        query.Parameters.AddWithValue(holding); query.Parameters.AddWithValue(waiting);
        while (!Equals(true,await query.ExecuteScalarAsync(timeout.Token))) await Task.Delay(10,timeout.Token);
    }

    [Fact]
    public async Task Cutover_rejects_history_committed_while_waiting_for_a_legacy_write()
    {
        await using var installer=new NpgsqlConnection(db.MigrationConnectionString); await installer.OpenAsync();
        await using var observer=new NpgsqlConnection(db.AdminConnectionString); await observer.OpenAsync();
        await PostgresFixture.ExecuteAsync(installer,"SET default_transaction_isolation='repeatable read'");
        await using var legacy=await owner.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await ReceiverTrustCutover.RequireLocalWriteAllowedAsync(owner,legacy,default);
        await using var write=new NpgsqlCommand("SELECT platform.replace_integration_receiver_trust($1,0,gen_random_uuid())",owner,legacy);
        write.Parameters.AddWithValue(Snapshot());
        Assert.Equal(1L,await write.ExecuteScalarAsync());
        var installing=PostgresFixture.ExecuteAsync(installer,await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/recovery/receiver-trust-local-fence.sql")));
        await WaitUntilBlocked(observer,installer.ProcessID,owner.ProcessID);
        await legacy.CommitAsync();
        var failed=await Assert.ThrowsAsync<PostgresException>(()=>installing);
        Assert.Equal("RECEIVER_TRUST_ENROLLMENT_REQUIRED",failed.MessageText);
        await using var absent=new NpgsqlCommand("SELECT to_regnamespace('trust_witness_local') IS NULL",observer);
        Assert.Equal(true,await absent.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Cutover_serializes_with_a_concurrent_legacy_trust_publication()
    {
        await using var installing=new NpgsqlConnection(db.MigrationConnectionString); await installing.OpenAsync();
        await using var legacy=new NpgsqlConnection(db.MigrationConnectionString); await legacy.OpenAsync();
        await using var observer=new NpgsqlConnection(db.AdminConnectionString); await observer.OpenAsync();
        await using var hold=await owner.BeginTransactionAsync();
        await PostgresFixture.ExecuteAsync(owner,"LOCK TABLE platform.integration_receiver_trust_history IN SHARE MODE");
        var install=PostgresFixture.ExecuteAsync(installing,await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/recovery/receiver-trust-local-fence.sql")));
        await WaitUntilBlocked(observer,installing.ProcessID,owner.ProcessID);
        var publication=IntegrationReceiverTrustStore.ReplaceAsync(legacy,Snapshot(),0,Guid.NewGuid(),default);
        await WaitUntilBlocked(observer,legacy.ProcessID,installing.ProcessID);
        await hold.CommitAsync();
        await install;
        var denied=await Assert.ThrowsAsync<InvalidOperationException>(()=>publication);
        Assert.Equal(ReceiverTrustCutover.Required,denied.Message);
        Assert.Null(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default));
    }

    [Fact]
    public async Task Operator_process_publishes_retries_and_reconciles_witnessed_revocation()
    {
        var files=Directory.CreateTempSubdirectory("crm-trust-cli-");
        try { await CheckWitnessProcess(files.FullName); } finally { files.Delete(recursive:true); }
    }

    private async Task CheckWitnessProcess(string directory)
    {
        await using var external=new PostgresFixture(durableCommits:true);
        await external.InitializeAsync();
        async Task<string> EnableTls(PostgresFixture fixture,string name,string profile)
        {
            // Only the public certificate leaves the disposable PostgreSQL container.
            var cert=await fixture.Container.ExecAsync(["sh","-ec","""
                openssl req -new -x509 -newkey rsa:2048 -nodes -sha256 -days 1 -subj /CN=localhost -addext subjectAltName=DNS:localhost,IP:127.0.0.1 -keyout /tmp/fixture-pg.key -out /tmp/fixture-pg.crt >/dev/null 2>&1
                chown postgres /tmp/fixture-pg.key && chmod 600 /tmp/fixture-pg.key
                """]);
            Assert.Equal(0,cert.ExitCode);
            var ca=Path.Combine(directory,name+".crt");
            await File.WriteAllBytesAsync(ca,await fixture.Container.ReadFileAsync("/tmp/fixture-pg.crt"));
            await using var admin=new NpgsqlConnection(fixture.AdminConnectionString); await admin.OpenAsync();
            foreach (var sql in new[] { "ALTER SYSTEM SET ssl_cert_file='/tmp/fixture-pg.crt'","ALTER SYSTEM SET ssl_key_file='/tmp/fixture-pg.key'",
                "ALTER SYSTEM SET ssl=on","SELECT pg_reload_conf()" }) await PostgresFixture.ExecuteAsync(admin,sql);
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var ssl=new NpgsqlCommand("SHOW ssl",admin);
            while (!Equals("on",await ssl.ExecuteScalarAsync(timeout.Token))) await Task.Delay(20,timeout.Token);
            return new NpgsqlConnectionStringBuilder(profile){Host="localhost",SslMode=SslMode.VerifyFull,RootCertificate=ca,Pooling=false}.ConnectionString;
        }
        var local=await EnableTls(db,"crm",db.MigrationConnectionString);
        var remote=await EnableTls(external,"witness",external.ApplicationConnectionString);
        await using var installer=new NpgsqlConnection(external.MigrationConnectionString); await installer.OpenAsync();
        await using var admin=new NpgsqlConnection(db.AdminConnectionString); await admin.OpenAsync();
        await using var remoteAdmin=new NpgsqlConnection(external.AdminConnectionString); await remoteAdmin.OpenAsync();
        await PostgresFixture.ExecuteAsync(admin,$"GRANT EXECUTE ON FUNCTION pg_catalog.pg_control_system() TO {PostgresFixture.Quote(db.MigrationRole)}");
        await PostgresFixture.ExecuteAsync(remoteAdmin,$"GRANT EXECUTE ON FUNCTION pg_catalog.pg_control_system() TO {PostgresFixture.Quote(external.ApplicationRole)}");
        async Task Install(NpgsqlConnection ddl,string file)=>await PostgresFixture.ExecuteAsync(ddl,
            await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/recovery",file)));
        await Install(owner,"receiver-trust-local-fence.sql");
        await Install(admin,"receiver-trust-ownership-reader.sql");
        await PostgresFixture.ExecuteAsync(admin,$"GRANT EXECUTE ON FUNCTION trust_witness_local.ownership_matches() TO {PostgresFixture.Quote(db.MigrationRole)}");
        await Install(installer,"receiver-trust-witness.sql");
        var role=PostgresFixture.Quote(external.ApplicationRole);
        await PostgresFixture.ExecuteAsync(installer,$"GRANT USAGE ON SCHEMA trust_witness TO {role}; GRANT SELECT ON ALL TABLES IN SCHEMA trust_witness TO {role}; GRANT EXECUTE ON FUNCTION trust_witness.record(uuid,bigint,uuid,bytea,integer) TO {role}");
        await using var identity=new NpgsqlCommand("SELECT id FROM trust_witness.stream",installer);
        var stream=(Guid)(await identity.ExecuteScalarAsync())!;
        await PostgresFixture.ExecuteAsync(admin,$"SELECT trust_witness_guard.pin_stream('{stream}')");
        await using var pinCheck=new NpgsqlCommand("SELECT trust_witness_guard.pin_stream(gen_random_uuid())",admin);
        Assert.Equal(false,await pinCheck.ExecuteScalarAsync());
        await using var appRole=new NpgsqlConnection(db.ApplicationConnectionString); await appRole.OpenAsync();
        foreach (var attempt in new[] { "DELETE FROM trust_witness_guard.cutover","DROP TABLE trust_witness_guard.cutover",
            "DROP SCHEMA trust_witness_guard CASCADE","SELECT trust_witness_guard.pin_stream(gen_random_uuid())" })
        {
            foreach (var ordinary in new[]{appRole,owner})
            {
                var denied=await Assert.ThrowsAsync<PostgresException>(()=>PostgresFixture.ExecuteAsync(ordinary,attempt));
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
            }
        }
        var path=Path.Combine(directory,"trust.json");
        async Task<MigratorProcess.Result> Run(string crm,params string[] args)=>await MigratorProcess.RunAsync(crm,null,
            arguments:["--receiver-trust-witness",..args],environment:new Dictionary<string,string?> { ["ConnectionStrings__ReceiverTrustWitness"]=remote });
        Task<MigratorProcess.Result> Publish(Guid op,string revision)=>Run(local,"publish",stream.ToString("D"),op.ToString("D"),revision,path);
        var initial=JsonNode.Parse(Snapshot())!;
        await File.WriteAllBytesAsync(path,JsonSerializer.SerializeToUtf8Bytes(initial));
        File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        var first=Guid.NewGuid();
        async Task<MigratorProcess.Result> WithWitness(string? profile)=>await MigratorProcess.RunAsync(local,null,
            arguments:["--receiver-trust-witness","publish",stream.ToString("D"),first.ToString("D"),"0",path],
            environment:new Dictionary<string,string?> { ["ConnectionStrings__ReceiverTrustWitness"]=profile });
        var sameCluster=await WithWitness(local);
        Assert.Equal(1,sameCluster.ExitCode); Assert.Contains("RECEIVER_TRUST_WITNESS_PROFILE_INVALID",sameCluster.StandardError);
        var noWitness=await WithWitness(null);
        Assert.Equal(1,noWitness.ExitCode); Assert.Contains("RECEIVER_TRUST_WITNESS_PROFILE_INVALID",noWitness.StandardError);
        var wrongCa=await WithWitness(new NpgsqlConnectionStringBuilder(remote){RootCertificate=Path.Combine(directory,"crm.crt")}.ConnectionString);
        Assert.Equal(1,wrongCa.ExitCode);
        Assert.Null(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default));
        var legacyPath=Path.Combine(directory,"legacy.json");
        await File.WriteAllBytesAsync(legacyPath,JsonSerializer.SerializeToUtf8Bytes(new { expectedRevision=0,trust=initial }));
        foreach (var legacy in new[] { "--receiver-trust","--installation-policy" })
        {
            var blocked=await MigratorProcess.RunAsync(local,null,arguments:[legacy,legacyPath],
                environment:new Dictionary<string,string?> { ["ConnectionStrings__ReceiverTrustWitness"]=remote });
            Assert.Equal(1,blocked.ExitCode); Assert.Contains("RECEIVER_TRUST_WITNESS_REQUIRED",blocked.StandardError);
        }
        Assert.Null(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default));
        var started=await Publish(first,"0");
        Assert.Equal(0,started.ExitCode); Assert.Contains("receiver_trust_witness_published",started.StandardOutput);
        Assert.Equal(0,(await Run(local,"verify",stream.ToString("D"))).ExitCode);
        const string dump="/tmp/cli-trust-prior.dump";
        Assert.Equal(0,(await db.Container.ExecAsync(["pg_dump","-U","postgres","-Fc","-f",dump,db.DatabaseName])).ExitCode);
        initial["receivers"]![0]!["status"]="revoked";
        await File.WriteAllBytesAsync(path,JsonSerializer.SerializeToUtf8Bytes(initial));
        var altered=await Publish(first,"0");
        Assert.Equal(1,altered.ExitCode); Assert.Contains("RECEIVER_TRUST_WITNESS_CLAIM_CONFLICT",altered.StandardError);
        var revoke=Guid.NewGuid();
        await PostgresFixture.ExecuteAsync(installer,"""
            CREATE FUNCTION trust_witness.fixture_interrupt() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'fixture unavailable'; END $$;
            CREATE TRIGGER fixture_interrupt BEFORE INSERT ON trust_witness.confirmations FOR EACH ROW EXECUTE FUNCTION trust_witness.fixture_interrupt()
            """);
        var unknown=await Publish(revoke,"1");
        Assert.Equal(1,unknown.ExitCode); Assert.Contains("RECEIVER_TRUST_WITNESS_UNKNOWN",unknown.StandardError);
        Assert.Contains(revoke.ToString("N"),unknown.StandardError);
        Assert.Equal(1,(await Run(local,"verify",stream.ToString("D"))).ExitCode);
        await PostgresFixture.ExecuteAsync(installer,"DROP TRIGGER fixture_interrupt ON trust_witness.confirmations");
        Assert.Equal(0,(await Publish(revoke,"1")).ExitCode);
        Assert.Equal(0,(await Publish(revoke,"1")).ExitCode);
        Assert.Equal(0,(await Run(local,"verify",stream.ToString("D"))).ExitCode);
        var current=await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default);
        Assert.Equal(2,current!.Revision); Assert.False(current.Snapshot.Receivers.Single().Active);
        await using var count=new NpgsqlCommand("SELECT count(*) FROM trust_witness.confirmations",installer);
        Assert.Equal(2L,await count.ExecuteScalarAsync());
        const string clone="cli_trust_old";
        Assert.Equal(0,(await db.Container.ExecAsync(["createdb","-U","postgres",clone])).ExitCode);
        Assert.Equal(0,(await db.Container.ExecAsync(["pg_restore","--exit-on-error","-U","postgres","-d",clone,dump])).ExitCode);
        var stale=await Run(new NpgsqlConnectionStringBuilder(local){Database=clone}.ConnectionString,"verify",stream.ToString("D"));
        Assert.Equal(1,stale.ExitCode); Assert.Contains("RECEIVER_TRUST_WITNESS_HISTORY_DIVERGED",stale.StandardError);
        var localFailures=new List<string>();
        await File.WriteAllBytesAsync(legacyPath,JsonSerializer.SerializeToUtf8Bytes(new { expectedRevision=2,trust=initial }));
        foreach (var legacy in new[] { "--receiver-trust","--installation-policy" })
        {
            if (legacy=="--installation-policy") await File.WriteAllTextAsync(legacyPath,
                """{"trust":{"publishers":[],"namespaces":[]},"allowedOrigins":["https://module.example"],"privateNetworks":[],"expectedTrustRevision":0,"expectedEgressRevision":0}""");
            var blocked=await MigratorProcess.RunAsync(local,null,arguments:[legacy,legacyPath],
                environment:new Dictionary<string,string?> { ["ConnectionStrings__ReceiverTrustWitness"]=null });
            if (blocked.ExitCode!=1 || !blocked.StandardError.Contains("RECEIVER_TRUST_WITNESS_REQUIRED",StringComparison.Ordinal)) localFailures.Add(legacy);
        }
        var link=Path.Combine(directory,"linked-snapshot");
        File.CreateSymbolicLink(link,path);
        async Task<MigratorProcess.Result> UnsafeFile(string candidate)=>await Run(local,"publish",stream.ToString("D"),
            Guid.NewGuid().ToString("D"),"2",candidate);
        var linked=await UnsafeFile(link);
        if (linked.ExitCode!=1 || !linked.StandardError.Contains("RECEIVER_TRUST_WITNESS_INPUT_INVALID",StringComparison.Ordinal)) localFailures.Add("symlink");
        Assert.Empty(localFailures);
        var fifo=Path.Combine(directory,"fifo");
        using var mkfifo=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("mkfifo") { ArgumentList={fifo} })!;
        await mkfifo.WaitForExitAsync(); Assert.Equal(0,mkfifo.ExitCode);
        var special=await UnsafeFile(fifo).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1,special.ExitCode); Assert.Contains("RECEIVER_TRUST_WITNESS_INPUT_INVALID",special.StandardError);
        await using var claims=new NpgsqlCommand("SELECT count(*) FROM trust_witness.claims",installer);
        Assert.Equal(2L,await claims.ExecuteScalarAsync());

    }

    private static async Task CheckAsyncConfirmationFlush(PostgresFixture external,NpgsqlConnection crm,NpgsqlConnection admin,
        NpgsqlConnection verifier,Guid stream,Guid operation)
    {
        async Task<object?> Scalar(string sql)
        {
            await using var command=new NpgsqlCommand(sql,admin);
            return await command.ExecuteScalarAsync();
        }
        // Commit the absence first, so loss of the later asynchronous confirmation really leaves a pending claim.
        await PostgresFixture.ExecuteAsync(admin,"SET synchronous_commit=on; DELETE FROM trust_witness.confirmations WHERE revision=1");
        Assert.False((await ReceiverTrustWitness.MatchesAsync(crm,verifier,stream,default)).Success);
        var walWriter=(int)(await Scalar("SELECT pid FROM pg_stat_activity WHERE backend_type='walwriter'"))!;
        Assert.Equal(0,(await external.Container.ExecAsync(["sh","-c","kill -STOP \"$1\"","trust-wal",walWriter.ToString()])).ExitCode);
        try
        {
            await using (var transaction=await admin.BeginTransactionAsync())
            {
                await PostgresFixture.ExecuteAsync(admin,$"INSERT INTO trust_witness.confirmations VALUES(1,'{operation}')");
                await PostgresFixture.ExecuteAsync(admin,"SET CONSTRAINTS ALL IMMEDIATE; SET LOCAL synchronous_commit=off");
                Assert.False((await ReceiverTrustWitness.MatchesAsync(crm,verifier,stream,default)).Success);
                await transaction.CommitAsync();
            }
            var lsn=(string)(await Scalar("SELECT pg_current_wal_insert_lsn()::text FROM trust_witness.confirmations WHERE revision=1"))!;
            var durable=$"SELECT pg_current_wal_flush_lsn()>='{lsn}'::pg_lsn";
            Assert.Equal(false,await Scalar(durable));
            Assert.True((await ReceiverTrustWitness.MatchesAsync(crm,verifier,stream,default)).Success);
            Assert.Equal(true,await Scalar(durable));
        }
        finally { Assert.Equal(0,(await external.Container.ExecAsync(["sh","-c","kill -CONT \"$1\"","trust-wal",walWriter.ToString()])).ExitCode); }
    }

    [Fact(DisplayName="trust-witness-independent-commit-and-restore")]
    public async Task Independent_trust_witness_denies_uncertain_claim_and_stale_restore()
    {
        await using var external=new PostgresFixture(reloadableDurability:true);
        await external.InitializeAsync();
        await using var installer=new NpgsqlConnection(external.MigrationConnectionString); await installer.OpenAsync();
        await PostgresFixture.ExecuteAsync(installer,await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/recovery/receiver-trust-witness.sql")));
        await PostgresFixture.ExecuteAsync(owner,await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/recovery/receiver-trust-local-fence.sql")));
        await using var crmInstaller=new NpgsqlConnection(db.AdminConnectionString); await crmInstaller.OpenAsync();
        await PostgresFixture.ExecuteAsync(crmInstaller,await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/recovery/receiver-trust-ownership-reader.sql")));
        await PostgresFixture.ExecuteAsync(crmInstaller,$"GRANT EXECUTE ON FUNCTION trust_witness_local.ownership_matches() TO {PostgresFixture.Quote(db.MigrationRole)}");
        var role=PostgresFixture.Quote(external.ApplicationRole);
        await PostgresFixture.ExecuteAsync(installer,$"GRANT USAGE ON SCHEMA trust_witness TO {role}; GRANT SELECT ON ALL TABLES IN SCHEMA trust_witness TO {role}; GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA trust_witness TO {role}");
        await using var witness=new NpgsqlConnection(external.ApplicationConnectionString); await witness.OpenAsync();
        await using var visibility=new NpgsqlCommand($"""
            SELECT NOT pg_has_role('{db.MigrationRole}','crm_trust_ownership_reader','MEMBER')
              AND NOT pg_has_role('{db.ApplicationRole}','crm_trust_ownership_reader','MEMBER')
              AND NOT has_function_privilege('{db.ApplicationRole}','trust_witness_local.ownership_matches()','EXECUTE')
              AND NOT rolcanlogin AND NOT rolbypassrls
            FROM pg_roles WHERE rolname='crm_trust_ownership_reader'
            """,crmInstaller);
        Assert.Equal(true,await visibility.ExecuteScalarAsync());
        await using var idQuery=new NpgsqlCommand("SELECT id FROM trust_witness.stream",witness);
        var stream=(Guid)(await idQuery.ExecuteScalarAsync())!;
        await PostgresFixture.ExecuteAsync(crmInstaller,$"SELECT trust_witness_guard.pin_stream('{stream}')");
        // Assert the setting at COMMIT, after SECURITY DEFINER function settings unwind.
        async Task RequireDurable(NpgsqlConnection ddl, NpgsqlConnection writer, string schema, string table)
        {
            await PostgresFixture.ExecuteAsync(ddl,$"""
                CREATE FUNCTION {schema}.fixture_check_flush() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF current_setting('synchronous_commit') <> 'on' THEN RAISE EXCEPTION 'fixture commit not durable'; END IF;
                    RETURN NEW;
                END $$;
                CREATE CONSTRAINT TRIGGER fixture_check_flush AFTER INSERT ON {schema}.{table}
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {schema}.fixture_check_flush();
                """);
            await PostgresFixture.ExecuteAsync(writer,"SET synchronous_commit=off");
        }
        await RequireDurable(installer,witness,"trust_witness","claims");
        await RequireDurable(owner,owner,"platform","integration_receiver_trust_history");
        await PostgresFixture.ExecuteAsync(installer,"CREATE CONSTRAINT TRIGGER witness_confirmation_flush AFTER INSERT ON trust_witness.confirmations DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION trust_witness.fixture_check_flush()");

        var initial=JsonNode.Parse(Snapshot())!.AsObject();
        var second=JsonNode.Parse(Snapshot())!.AsObject();
        second["receivers"]![0]!["certificateSha256"]=new string('b',64);
        second["bindings"]![0]!["clientId"]="second-client";
        initial["receivers"]!.AsArray().Add(second["receivers"]![0]!.DeepClone());
        initial["bindings"]!.AsArray().Add(second["bindings"]![0]!.DeepClone());
        var historic=second["bindings"]![0]!.DeepClone();
        historic["clientId"]="historic-client";
        initial["bindings"]!.AsArray().Add(historic);
        var initialBytes=JsonSerializer.SerializeToUtf8Bytes(initial);
        // Hold the external stream until both publishers are actually waiting at the database.
        await using var guard=await installer.BeginTransactionAsync();
        await using (var hold=new NpgsqlCommand("LOCK TABLE trust_witness.claims IN ACCESS EXCLUSIVE MODE",installer,guard))
            await hold.ExecuteNonQueryAsync();
        var competingIds=new[]{Guid.NewGuid(),Guid.NewGuid()};
        async Task<ReceiverTrustWitnessResult> Contend(Guid op)
        {
            await using var crmSession=new NpgsqlConnection(db.MigrationConnectionString); await crmSession.OpenAsync();
            await using var remote=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(external.ApplicationConnectionString){ApplicationName="trust-contender"}.ConnectionString);
            await remote.OpenAsync();
            await PostgresFixture.ExecuteAsync(remote,"SET synchronous_commit=off");
            return await ReceiverTrustWitness.PublishAsync(crmSession,remote,stream,0,op,initialBytes,default);
        }
        var contenders=competingIds.Select(Contend).ToArray();
        await using var observer=new NpgsqlConnection(external.AdminConnectionString); await observer.OpenAsync();
        await using var waiters=new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE application_name='trust-contender' AND wait_event_type='Lock'",observer);
        using var waitTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!Equals(2L,await waiters.ExecuteScalarAsync(waitTimeout.Token))) await Task.Delay(30,waitTimeout.Token);
        await guard.CommitAsync();
        var outcomes=await Task.WhenAll(contenders);
        var winner=Assert.Single(outcomes,x=>x.Success);
        var loser=Assert.Single(outcomes,x=>!x.Success);
        Assert.Equal("RECEIVER_TRUST_WITNESS_CLAIM_CONFLICT",loser.Reason);
        await using var raceSummary=new NpgsqlCommand("SELECT c.operation FROM trust_witness.claims c JOIN trust_witness.confirmations f USING(revision,operation) WHERE c.revision=1",witness);
        Assert.Equal(winner.CorrelationId,await raceSummary.ExecuteScalarAsync());
        await using var raceCounts=new NpgsqlCommand("SELECT (SELECT count(*) FROM trust_witness.claims WHERE revision=1)=1 AND (SELECT count(*) FROM trust_witness.confirmations WHERE revision=1)=1",witness);
        Assert.Equal(true,await raceCounts.ExecuteScalarAsync());
        await using var localWinner=new NpgsqlCommand("SELECT correlation_id FROM platform.integration_receiver_trust_history WHERE revision=1",owner);
        Assert.Equal(winner.CorrelationId,await localWinner.ExecuteScalarAsync());

        Assert.True((await ReceiverTrustWitness.MatchesAsync(owner,witness,stream,default)).Success);

        var unsafeTrustMatches=new List<string>();
        foreach (var (database,session,label) in new[] {
            (crmInstaller,owner,"crm"),(observer,witness,"witness") })
        {
            async Task SetDurability(string setting,string value)
            {
                await PostgresFixture.ExecuteAsync(database,$"ALTER SYSTEM SET {setting}='{value}'");
                await PostgresFixture.ExecuteAsync(database,"SELECT pg_reload_conf()");
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await using var readSetting=new NpgsqlCommand($"SHOW {setting}",session);
                while (!Equals(value,await readSetting.ExecuteScalarAsync(timeout.Token))) await Task.Delay(15,timeout.Token);
            }
            foreach (var setting in new[] { "fsync","full_page_writes" })
            {
                await SetDurability(setting,"off");
                try
                {
                    var result=await ReceiverTrustWitness.MatchesAsync(owner,witness,stream,default);
                    if (result.Success || result.Reason!="RECEIVER_TRUST_WITNESS_DURABILITY_UNVERIFIED" || result.CorrelationId==Guid.Empty)
                        unsafeTrustMatches.Add(label+" "+setting);
                }
                finally { await SetDurability(setting,"on"); }
            }
        }
        foreach (var (session,label) in new[] { (owner,"crm"),(witness,"witness") })
        {
            // Flush the tail before switching mode: an optional WAL marker cannot establish writability.
            await PostgresFixture.ExecuteAsync(session,"SELECT pg_logical_emit_message(false,'fixture_trust_flush',''::text,true)");
            await PostgresFixture.ExecuteAsync(session,"SET default_transaction_read_only=on");
            try
            {
                await using var readOnly=new NpgsqlCommand("SELECT current_setting('transaction_read_only')='on' AND NOT pg_is_in_recovery() AND pg_current_wal_flush_lsn()>=pg_current_wal_insert_lsn()",session);
                Assert.Equal(true,await readOnly.ExecuteScalarAsync());
                var result=await ReceiverTrustWitness.MatchesAsync(owner,witness,stream,default);
                if (result.Success || result.Reason!="RECEIVER_TRUST_WITNESS_DURABILITY_UNVERIFIED" || result.CorrelationId==Guid.Empty)
                    unsafeTrustMatches.Add(label+" read-only observation");
            }
            finally { await PostgresFixture.ExecuteAsync(session,"RESET default_transaction_read_only"); }
            Assert.True((await ReceiverTrustWitness.MatchesAsync(owner,witness,stream,default)).Success);
        }
        Assert.Empty(unsafeTrustMatches);
        await using (var older=await witness.BeginTransactionAsync(IsolationLevel.RepeatableRead))
        {
            var unknown=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>ReceiverTrustWitness.MatchesAsync(owner,witness,stream,default));
            Assert.Equal("RECEIVER_TRUST_WITNESS_UNKNOWN",unknown.Reason);
            await older.RollbackAsync();
        }
        await CheckAsyncConfirmationFlush(external,owner,observer,witness,stream,winner.CorrelationId);

        var reassigned=initial.DeepClone();
        reassigned["bindings"]![0]!["tenantId"]=Guid.NewGuid().ToString("D");
        var invalidOp=Guid.NewGuid();
        var invalidBytes=JsonSerializer.SerializeToUtf8Bytes(reassigned);
        async Task DropRejection(string connectionString,bool dropWitness,int ordinal)
        {
            var options=new NpgsqlConnectionStringBuilder(connectionString){SslMode=SslMode.Disable,Pooling=false};
            await using var proxy=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port);
            options.Host="127.0.0.1"; options.Port=proxy.Port;
            await using var lost=new NpgsqlConnection(options.ConnectionString); await lost.OpenAsync();
            proxy.DropCommitAcknowledgement(ordinal);
            var unknown=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>ReceiverTrustWitness.PublishAsync(
                dropWitness ? owner : lost,dropWitness ? lost : witness,stream,1,invalidOp,invalidBytes,default));
            Assert.True(proxy.DroppedCommit); Assert.Equal(invalidOp,unknown.CorrelationId);
        }
        await DropRejection(db.MigrationConnectionString,false,1);
        Assert.False((await ReceiverTrustWitness.MatchesAsync(owner,witness,stream,default)).Success);
        Assert.False((await ReceiverTrustWitness.PublishAsync(owner,witness,stream,1,Guid.NewGuid(),initialBytes,default)).Success);
        await DropRejection(external.ApplicationConnectionString,true,2);
        var invalid=await ReceiverTrustWitness.PublishAsync(owner,witness,stream,1,invalidOp,invalidBytes,default);
        Assert.False(invalid.Success);
        Assert.Equal("RECEIVER_TRUST_WITNESS_POLICY_REJECTED",invalid.Reason);
        Assert.Equal(invalidOp,invalid.CorrelationId);
        Assert.True((await ReceiverTrustWitness.MatchesAsync(owner,witness,stream,default)).Success);
        Assert.Equal(1,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);

        // Preserve an actual pre-revocation logical dump without copying witness state.
        const string file="/tmp/receiver-trust-checkpoint.dump";
        var saved=await db.Container.ExecAsync(["pg_dump","-U","postgres","-Fc","-f",file,db.DatabaseName]);
        Assert.Equal(0,saved.ExitCode);
        var revoked=initial.DeepClone(); revoked["receivers"]![0]!["status"]="revoked";
        revoked["bindings"]!.AsArray().RemoveAt(2);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(revoked);
        var operation=Guid.NewGuid();
        async Task Drop(string connectionString,bool externalDrop,int ordinal)
        {
            var options=new NpgsqlConnectionStringBuilder(connectionString) { SslMode=SslMode.Disable,Pooling=false };
            await using var proxy=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port);
            options.Host="127.0.0.1"; options.Port=proxy.Port;
            await using var connection=new NpgsqlConnection(options.ConnectionString); await connection.OpenAsync();
            proxy.DropCommitAcknowledgement(ordinal);
            var error=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>ReceiverTrustWitness.PublishAsync(
                externalDrop ? owner : connection, externalDrop ? connection : witness,stream,1,operation,bytes,default));
            Assert.Equal(operation,error.CorrelationId); Assert.True(proxy.DroppedCommit);
        }
        await Drop(external.ApplicationConnectionString,true,1);
        Assert.Equal(1,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
        Assert.False((await ReceiverTrustWitness.MatchesAsync(owner,witness,stream,default)).Success);
        Assert.False((await ReceiverTrustWitness.PublishAsync(owner,witness,stream,1,Guid.NewGuid(),bytes,default)).Success);
        await Drop(db.MigrationConnectionString,false,1);
        Assert.Equal(2,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
        Assert.False((await ReceiverTrustWitness.MatchesAsync(owner,witness,stream,default)).Success);
        await Drop(external.ApplicationConnectionString,true,2);
        Assert.True((await ReceiverTrustWitness.PublishAsync(owner,witness,stream,1,operation,bytes,default)).Success);
        Assert.True((await ReceiverTrustWitness.MatchesAsync(owner,witness,stream,default)).Success);
        var head=(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!;
        Assert.False(head.Snapshot.Receivers[0].Active); Assert.True(head.Snapshot.Receivers[1].Active);
        Assert.NotEqual(head.Snapshot.Bindings[0].TenantId,head.Snapshot.Bindings[1].TenantId);
        await using (var rows=new NpgsqlCommand("SELECT count(*) FROM trust_witness.claims c JOIN trust_witness.rejections r USING(operation) WHERE c.revision=2",witness))
            Assert.Equal(1L,await rows.ExecuteScalarAsync());
        await using (var late=new NpgsqlCommand("SELECT trust_witness_local.apply(@s,2,@op,@bytes)",owner))
        {
            late.Parameters.AddWithValue("s",stream); late.Parameters.AddWithValue("op",invalidOp); late.Parameters.AddWithValue("bytes",invalidBytes);
            Assert.Equal(3,await late.ExecuteScalarAsync());
        }
        var denied=await Assert.ThrowsAsync<PostgresException>(()=>PostgresFixture.ExecuteAsync(witness,"DELETE FROM trust_witness.claims"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);

        const string clone="receiver_trust_restore";
        Assert.Equal(0,(await db.Container.ExecAsync(["createdb","-U","postgres",clone])).ExitCode);
        Assert.Equal(0,(await db.Container.ExecAsync(["pg_restore","--exit-on-error","-U","postgres","-d",clone,file])).ExitCode);
        await using var restored=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.MigrationConnectionString){Database=clone}.ConnectionString);
        await restored.OpenAsync();
        Assert.False((await ReceiverTrustWitness.MatchesAsync(restored,witness,stream,default)).Success);
        var rejected=await ReceiverTrustWitness.PublishAsync(restored,witness,stream,1,operation,bytes,default);
        Assert.False(rejected.Success); Assert.Equal("RECEIVER_TRUST_WITNESS_HISTORY_DIVERGED",rejected.Reason);
        Assert.Equal(operation,rejected.CorrelationId);
        Assert.Equal(1,(await IntegrationReceiverTrustStore.ReadCandidateAsync(restored,default))!.Revision);

        // A privileged out-of-band CRM commit is observable while present, but if that
        // commit alone is rolled back, this external stream has no record of its existence.
        var beforeDirect=await db.Container.ExecAsync(["pg_dump","-U","postgres","-Fc","-f",file,db.DatabaseName]);
        Assert.Equal(0,beforeDirect.ExitCode);
        // A trusted owner can deliberately bypass operator commands by invoking the underlying SQL directly.
        await using var bypass=new NpgsqlCommand("SELECT platform.replace_integration_receiver_trust($1,2,$2)",owner);
        bypass.Parameters.AddWithValue(initialBytes); bypass.Parameters.AddWithValue(Guid.NewGuid());
        Assert.Equal(3L,await bypass.ExecuteScalarAsync());
        Assert.False((await ReceiverTrustWitness.MatchesAsync(owner,witness,stream,default)).Success);
        const string untrackedClone="receiver_trust_untracked_restore";
        Assert.Equal(0,(await db.Container.ExecAsync(["createdb","-U","postgres",untrackedClone])).ExitCode);
        Assert.Equal(0,(await db.Container.ExecAsync(["pg_restore","--exit-on-error","-U","postgres","-d",untrackedClone,file])).ExitCode);
        await using var prior=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.MigrationConnectionString){Database=untrackedClone}.ConnectionString);
        await prior.OpenAsync();
        Assert.True((await ReceiverTrustWitness.MatchesAsync(prior,witness,stream,default)).Success);
        Assert.False((await ReceiverTrustWitness.MatchesAsync(prior,witness,Guid.NewGuid(),default)).Success);
        await using var restoreAdmin=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Database=untrackedClone}.ConnectionString);
        await restoreAdmin.OpenAsync();
        await PostgresFixture.ExecuteAsync(restoreAdmin,"CREATE TEMP TABLE original_owner AS SELECT * FROM platform.integration_receiver_client_owners WHERE client_id='historic-client'");
        await PostgresFixture.ExecuteAsync(restoreAdmin,"DELETE FROM platform.integration_receiver_client_owners WHERE client_id='historic-client'");
        Assert.False((await ReceiverTrustWitness.MatchesAsync(prior,witness,stream,default)).Success);
        var unsafeMatches=new List<string>();
        async Task CheckUnsafe(string name)
        {
            if ((await ReceiverTrustWitness.MatchesAsync(prior,witness,stream,default)).Success) unsafeMatches.Add(name);
        }
        // The comparing owner sees both revisions. The definer would see only revision 2,
        // which omits the historical client whose permanent owner was just deleted.
        await PostgresFixture.ExecuteAsync(restoreAdmin,"""
            ALTER TABLE platform.integration_receiver_trust_history ENABLE ROW LEVEL SECURITY;
            CREATE POLICY fixture_filtered_history ON platform.integration_receiver_trust_history
                FOR SELECT TO crm_trust_ownership_reader USING(revision=2)
            """);
        await CheckUnsafe("filtered history and missing historic owner");
        await PostgresFixture.ExecuteAsync(restoreAdmin,"""
            DROP POLICY fixture_filtered_history ON platform.integration_receiver_trust_history;
            ALTER TABLE platform.integration_receiver_trust_history DISABLE ROW LEVEL SECURITY
            """);
        await PostgresFixture.ExecuteAsync(restoreAdmin,"INSERT INTO platform.integration_receiver_client_owners SELECT * FROM original_owner");
        Assert.True((await ReceiverTrustWitness.MatchesAsync(prior,witness,stream,default)).Success);
        const string owners="platform.integration_receiver_client_owners";
        const string policy="integration_receiver_client_owners_tenant";
        const string tenantFilter="tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid";
        foreach (var (label,alter,reset) in new[] {
            ("RLS disabled",$"ALTER TABLE {owners} DISABLE ROW LEVEL SECURITY",$"ALTER TABLE {owners} ENABLE ROW LEVEL SECURITY"),
            ("RLS not forced",$"ALTER TABLE {owners} NO FORCE ROW LEVEL SECURITY",$"ALTER TABLE {owners} FORCE ROW LEVEL SECURITY"),
            ("unrestricted USING",$"ALTER POLICY {policy} ON {owners} USING(true)",$"ALTER POLICY {policy} ON {owners} USING({tenantFilter})"),
            ("unrestricted WITH CHECK",$"ALTER POLICY {policy} ON {owners} WITH CHECK(true)",$"ALTER POLICY {policy} ON {owners} WITH CHECK({tenantFilter})"),
            ("extra permissive write policy",$"CREATE POLICY fixture_insert ON {owners} FOR INSERT WITH CHECK(true)",$"DROP POLICY fixture_insert ON {owners}") })
        {
            await PostgresFixture.ExecuteAsync(restoreAdmin,alter);
            await CheckUnsafe(label);
            await PostgresFixture.ExecuteAsync(restoreAdmin,reset);
            Assert.True((await ReceiverTrustWitness.MatchesAsync(prior,witness,stream,default)).Success);
        }
        Assert.Empty(unsafeMatches);
        await PostgresFixture.ExecuteAsync(restoreAdmin,"UPDATE platform.integration_receiver_client_owners SET generation_id=gen_random_uuid() WHERE client_id='historic-client'");
        Assert.False((await ReceiverTrustWitness.MatchesAsync(prior,witness,stream,default)).Success);
        await PostgresFixture.ExecuteAsync(restoreAdmin,"UPDATE platform.integration_receiver_client_owners o SET generation_id=b.generation_id FROM original_owner b WHERE o.identity_hash=b.identity_hash");
        await PostgresFixture.ExecuteAsync(restoreAdmin,"INSERT INTO platform.integration_receiver_client_owners SELECT sha256('extra'::bytea),'https://extra.invalid','extra',gen_random_uuid(),gen_random_uuid(),gen_random_uuid()");
        Assert.False((await ReceiverTrustWitness.MatchesAsync(prior,witness,stream,default)).Success);
        await PostgresFixture.ExecuteAsync(restoreAdmin,"DELETE FROM platform.integration_receiver_client_owners WHERE client_id='extra'");
        Assert.True((await ReceiverTrustWitness.MatchesAsync(prior,witness,stream,default)).Success);
        await PostgresFixture.ExecuteAsync(restoreAdmin,"ALTER TABLE platform.integration_receiver_trust_history DISABLE TRIGGER integration_receiver_client_ownership_guard");
        Assert.False((await ReceiverTrustWitness.MatchesAsync(prior,witness,stream,default)).Success);
        await PostgresFixture.ExecuteAsync(restoreAdmin,"ALTER TABLE platform.integration_receiver_trust_history ENABLE ALWAYS TRIGGER integration_receiver_client_ownership_guard");
        await PostgresFixture.ExecuteAsync(restoreAdmin,"CREATE POLICY fixture_partial ON platform.integration_receiver_client_owners AS RESTRICTIVE FOR SELECT TO crm_trust_ownership_reader USING(false)");
        Assert.False((await ReceiverTrustWitness.MatchesAsync(prior,witness,stream,default)).Success);
        await PostgresFixture.ExecuteAsync(restoreAdmin,"DROP POLICY fixture_partial ON platform.integration_receiver_client_owners");
        Assert.True((await ReceiverTrustWitness.MatchesAsync(prior,witness,stream,default)).Success);
        await PostgresFixture.ExecuteAsync(prior,"DELETE FROM trust_witness_local.rejections");
        Assert.False((await ReceiverTrustWitness.MatchesAsync(prior,witness,stream,default)).Success);
        Assert.Equal(2,(await IntegrationReceiverTrustStore.ReadCandidateAsync(prior,default))!.Revision);

        await external.Container.StopAsync();
        var outageOp=Guid.NewGuid();
        var unavailable=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>ReceiverTrustWitness.PublishAsync(
            prior,witness,stream,2,outageOp,initialBytes,default));
        Assert.Equal(outageOp,unavailable.CorrelationId);
        Assert.Equal(2,(await IntegrationReceiverTrustStore.ReadCandidateAsync(prior,default))!.Revision);

    }

    [Theory]
    [InlineData("tenantId")]
    [InlineData("installationId")]
    [InlineData("generationId")]
    public async Task Removed_issuer_client_cannot_be_reassigned_to_another_installation(string changed)
    {
        var initial=JsonNode.Parse(Snapshot())!.AsObject();
        byte[] Bytes(JsonObject value) => Encoding.UTF8.GetBytes(value.ToJsonString());
        Assert.Equal(1L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,Bytes(initial),0,Guid.NewGuid(),default));
        var removed=initial.DeepClone().AsObject(); removed["bindings"]=new JsonArray();
        Assert.Equal(2L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,Bytes(removed),1,Guid.NewGuid(),default));
        var reassigned=initial.DeepClone().AsObject();
        reassigned["bindings"]![0]![changed]=Guid.NewGuid().ToString("D");
        await Assert.ThrowsAsync<PostgresException>(() => IntegrationReceiverTrustStore.ReplaceAsync(owner,Bytes(reassigned),2,Guid.NewGuid(),default));
        Assert.Equal(2L,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
        Assert.Equal(3L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,Bytes(initial),2,Guid.NewGuid(),default));
        var tenantId=Guid.Parse(initial["bindings"]![0]!["tenantId"]!.GetValue<string>());
        await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',@tenant,false)",owner)) { set.Parameters.AddWithValue("tenant",tenantId.ToString("D")); await set.ExecuteScalarAsync(); }
        await using (var count=new NpgsqlCommand("SELECT count(*) FROM platform.integration_receiver_client_owners",owner)) Assert.Equal(1L,await count.ExecuteScalarAsync());
        await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',@tenant,false)",owner)) { set.Parameters.AddWithValue("tenant",Guid.NewGuid().ToString("D")); await set.ExecuteScalarAsync(); }
        await using (var count=new NpgsqlCommand("SELECT count(*) FROM platform.integration_receiver_client_owners",owner)) Assert.Equal(0L,await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Ownership_migration_rejects_conflicting_historical_bindings_without_losing_history()
    {
        var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261128620000_IntegrationAuthorizationCertificateExpiry");
        var initial=JsonNode.Parse(Snapshot())!.AsObject();
        byte[] Bytes(JsonObject value) => Encoding.UTF8.GetBytes(value.ToJsonString());
        Assert.Equal(1L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,Bytes(initial),0,Guid.NewGuid(),default));
        var reassigned=initial.DeepClone().AsObject();
        reassigned["bindings"]![0]!["tenantId"]=Guid.NewGuid().ToString("D");
        Assert.Equal(2L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,Bytes(reassigned),1,Guid.NewGuid(),default));
        var error=await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync());
        Assert.Contains("INTEGRATION_CLIENT_OWNERSHIP_CONFLICT",error.MessageText);
        await using var count=new NpgsqlCommand("SELECT count(*) FROM platform.integration_receiver_trust_history",owner);
        Assert.Equal(2L,await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Ownership_downgrade_refuses_orphaned_owner_rows_and_keeps_rls_forced()
    {
        var tenant=Guid.NewGuid();
        await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',@tenant,false)",owner)) { set.Parameters.AddWithValue("tenant",tenant.ToString("D")); await set.ExecuteScalarAsync(); }
        await using (var insert=new NpgsqlCommand("INSERT INTO platform.integration_receiver_client_owners(identity_hash,issuer,client_id,tenant_id,installation_id,generation_id) VALUES(@hash,'https://issuer.example/','client',@tenant,@installation,@generation)",owner))
        {
            insert.Parameters.AddWithValue("hash",new byte[32]); insert.Parameters.AddWithValue("tenant",tenant);
            insert.Parameters.AddWithValue("installation",Guid.NewGuid()); insert.Parameters.AddWithValue("generation",Guid.NewGuid()); await insert.ExecuteNonQueryAsync();
        }
        var error=await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128620000_IntegrationAuthorizationCertificateExpiry"));
        Assert.Contains("receiver client ownership exists",error.MessageText);
        await using var rls=new NpgsqlCommand("SELECT relforcerowsecurity FROM pg_class WHERE oid='platform.integration_receiver_client_owners'::regclass",owner);
        Assert.Equal(true,await rls.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Concurrent_client_reassignment_cannot_race_the_first_binding()
    {
        var initial=JsonNode.Parse(Snapshot())!.AsObject();
        var reassigned=initial.DeepClone().AsObject(); reassigned["bindings"]![0]!["generationId"]=Guid.NewGuid().ToString("D");
        var firstBytes=Encoding.UTF8.GetBytes(initial.ToJsonString()); var secondBytes=Encoding.UTF8.GetBytes(reassigned.ToJsonString());
        await using var first=new NpgsqlConnection(db.MigrationConnectionString); await first.OpenAsync();
        await using var second=new NpgsqlConnection(db.MigrationConnectionString); await second.OpenAsync();
        await using var transaction=await first.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using (var command=new NpgsqlCommand("SELECT platform.replace_integration_receiver_trust(@snapshot,0,@correlation)",first,transaction))
        {
            command.Parameters.AddWithValue("snapshot",firstBytes); command.Parameters.AddWithValue("correlation",Guid.NewGuid());
            Assert.Equal(1L,await command.ExecuteScalarAsync());
        }
        var contender=IntegrationReceiverTrustStore.ReplaceAsync(second,secondBytes,0,Guid.NewGuid(),default);
        Assert.NotSame(contender,await Task.WhenAny(contender,Task.Delay(250)));
        await transaction.CommitAsync(); Assert.Null(await contender.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<PostgresException>(() => IntegrationReceiverTrustStore.ReplaceAsync(second,secondBytes,1,Guid.NewGuid(),default));
        Assert.Equal(1L,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
    }

    [Fact]
    public async Task Operator_command_updates_receiver_trust_once_and_rejects_stale_revision()
    {
        var path=Path.Combine(Path.GetTempPath(),"crm-receiver-policy-"+Guid.NewGuid().ToString("N")+".json");
        try
        {
            using var snapshot=JsonDocument.Parse(Snapshot());
            await File.WriteAllBytesAsync(path,JsonSerializer.SerializeToUtf8Bytes(new { expectedRevision=0,trust=snapshot.RootElement }));
            var first=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--receiver-trust",path]);
            Assert.Equal(0,first.ExitCode);
            Assert.Equal(1L,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
            var stale=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--receiver-trust",path]);
            Assert.NotEqual(0,stale.ExitCode);
            Assert.Equal(1L,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
        }
        finally { File.Delete(path); }
    }
    [Fact]
    public async Task Operator_update_is_validated_versioned_and_private()
    {
        Assert.Null(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default));
        Assert.Equal(1L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,Snapshot(),0,Guid.NewGuid(),default));
        var first=await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default); Assert.NotNull(first); Assert.Equal(1,first.Revision);
        Assert.Null(await IntegrationReceiverTrustStore.ReplaceAsync(owner,Snapshot(),0,Guid.NewGuid(),default));
        await Assert.ThrowsAsync<InvalidDataException>(() => IntegrationReceiverTrustStore.ReplaceAsync(owner,Encoding.UTF8.GetBytes("{}"),1,Guid.NewGuid(),default));
        Assert.Equal(1L,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        var denied=await Assert.ThrowsAsync<PostgresException>(() => IntegrationReceiverTrustStore.ReadCandidateAsync(app,default));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
        await using var admin=new NpgsqlConnection(db.AdminConnectionString); await admin.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => IntegrationReceiverTrustStore.ReplaceAsync(admin,Snapshot(),1,Guid.NewGuid(),default));
    }
    [Fact]
    public async Task Locked_reader_serializes_operator_change_and_observes_new_revision()
    {
        var initial=Snapshot(); var revoked=JsonNode.Parse(initial)!.AsObject(); revoked["receivers"]![0]!["status"]="revoked";
        Assert.Equal(1L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,initial,0,Guid.NewGuid(),default));
        await using var reader=new NpgsqlConnection(db.MigrationConnectionString); await reader.OpenAsync();
        await using var writer=new NpgsqlConnection(db.MigrationConnectionString); await writer.OpenAsync();
        await using var tx=await reader.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var current=await IntegrationReceiverTrustStore.ReadLockedAsync(reader,tx,default); Assert.NotNull(current); Assert.Equal(1,current.Revision);
        var update=IntegrationReceiverTrustStore.ReplaceAsync(writer,Encoding.UTF8.GetBytes(revoked.ToJsonString()),1,Guid.NewGuid(),default);
        Assert.NotSame(update,await Task.WhenAny(update,Task.Delay(250)));
        await tx.CommitAsync(); Assert.Equal(2L,await update.WaitAsync(TimeSpan.FromSeconds(5)));
        var next=await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default); Assert.NotNull(next); Assert.Equal(2,next.Revision); Assert.False(next.Snapshot.Receivers[0].Active);
    }
    [Fact]
    public async Task Lost_commit_acknowledgement_is_unknown_and_retry_preserves_one_revision()
    {
        var options=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString) { SslMode=SslMode.Disable,Pooling=false };
        await using var proxy=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port);
        options.Host="127.0.0.1"; options.Port=proxy.Port;
        await using var uncertain=new NpgsqlConnection(options.ConnectionString); await uncertain.OpenAsync();
        var payload=Snapshot(); var correlation=Guid.NewGuid(); proxy.DropNextCommitAcknowledgement();
        var error=await Assert.ThrowsAsync<BootstrapProcessingException>(() => IntegrationReceiverTrustStore.ReplaceAsync(uncertain,payload,0,correlation,default));
        Assert.Equal("INSTALL_COMMIT_UNKNOWN",error.Reason); Assert.Equal(correlation,error.CorrelationId); Assert.True(proxy.DroppedCommit);
        Assert.Null(await IntegrationReceiverTrustStore.ReplaceAsync(owner,payload,0,Guid.NewGuid(),default));
        Assert.Equal(1L,(await IntegrationReceiverTrustStore.ReadCandidateAsync(owner,default))!.Revision);
        var blocked=await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128590000_IntegrationAuthorizationNotBefore"));
        Assert.Contains("forward fix",blocked.MessageText);
    }
    [Fact]
    public async Task Readiness_rejects_public_execution_and_application_table_access()
    {
        await using (var grant=new NpgsqlCommand("GRANT EXECUTE ON FUNCTION platform.lock_integration_receiver_trust() TO PUBLIC",owner)) await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await using (var revoke=new NpgsqlCommand("REVOKE EXECUTE ON FUNCTION platform.lock_integration_receiver_trust() FROM PUBLIC",owner)) await revoke.ExecuteNonQueryAsync();
        await using (var grant=new NpgsqlCommand($"GRANT SELECT ON platform.integration_receiver_trust_head TO {PostgresFixture.Quote(db.ApplicationRole)}",owner)) await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await using (var revoke=new NpgsqlCommand($"REVOKE SELECT ON platform.integration_receiver_trust_head FROM {PostgresFixture.Quote(db.ApplicationRole)}",owner)) await revoke.ExecuteNonQueryAsync();
        await using (var disable=new NpgsqlCommand("ALTER TABLE platform.integration_receiver_trust_history DISABLE TRIGGER integration_receiver_client_ownership_guard",owner)) await disable.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await using (var enable=new NpgsqlCommand("ALTER TABLE platform.integration_receiver_trust_history ENABLE ALWAYS TRIGGER integration_receiver_client_ownership_guard",owner)) await enable.ExecuteNonQueryAsync();
        await using (var grant=new NpgsqlCommand($"GRANT SELECT ON platform.integration_receiver_client_owners TO {PostgresFixture.Quote(db.ApplicationRole)}",owner)) await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }
}
