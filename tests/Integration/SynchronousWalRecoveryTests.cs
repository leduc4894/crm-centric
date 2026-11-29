using System.Diagnostics;
using Integration.Fixtures;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class SynchronousWalRecoveryTests
{
    [Fact]
    public async Task Security_commit_waits_for_synchronous_wal_receiver()
    {
        await using var db=new PostgresFixture(durableCommits:true); await db.InitializeAsync();
        var options=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Pooling=false };
        await using var admin=new NpgsqlConnection(options.ConnectionString); await admin.OpenAsync();
        async Task<object?> Sql(string sql)
        {
            await using var command=new NpgsqlCommand(sql,admin); return await command.ExecuteScalarAsync();
        }
        await Sql("CREATE TABLE public.wal_recovery_fixture (id integer PRIMARY KEY, permission text NOT NULL)");
        var clientAddress=(string)(await Sql("SELECT host(inet_client_addr())"))!;
        Assert.True(System.Net.IPAddress.TryParse(clientAddress,out var parsed) && parsed.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork);
        var hba=await db.Container.ExecAsync(["sh","-c","printf 'host replication postgres %s/32 scram-sha-256\\n' \"$1\" >> \"$PGDATA/pg_hba.conf\"","sh",clientAddress]);
        Assert.Equal(0,hba.ExitCode); Assert.Equal(true,await Sql("SELECT pg_reload_conf()"));
        var name="crm-wal-receiver-"+Guid.NewGuid().ToString("N");
        var walDirectory=Path.Combine(Path.GetTempPath(),"crm-wal-recovery-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(walDirectory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var password=new NpgsqlConnectionStringBuilder(db.Container.GetConnectionString()).Password!;
        var port=db.Container.GetMappedPublicPort(5432);
        Process? witness=null;
        Task<string>? witnessError=null;
        Process StartWitness()
        {
            var start=new ProcessStartInfo("docker") { RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
            foreach (var arg in new[] { "run","--rm","--name",name,"--network","host","--mount","type=bind,source="+walDirectory+",target=/wal","--env","PGPASSWORD","--env","PGAPPNAME=crm_wal_witness",
                "--entrypoint","sh",ContainerImages.Pins["POSTGRES_IMAGE"],"-c",
                "exec pg_receivewal --host=127.0.0.1 --port="+port+" --username=postgres --directory=/wal --synchronous --no-loop" })
                start.ArgumentList.Add(arg);
            start.Environment["PGPASSWORD"]=password;
            var process=Process.Start(start)!;
            _=process.StandardOutput.ReadToEndAsync(); witnessError=process.StandardError.ReadToEndAsync(); return process;
        }
        async Task WaitForWitness(bool present)
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (true)
            {
                if (present && witness is { HasExited:true }) throw new InvalidOperationException((await witnessError!).Replace(password,"[redacted]",StringComparison.Ordinal));
                var count=(long)(await Sql("SELECT count(*) FROM pg_stat_replication WHERE application_name='crm_wal_witness' AND state='streaming'"))!;
                if ((count>0)==present) return;
                await Task.Delay(100,timeout.Token);
            }
        }
        try
        {
            witness=StartWitness(); await WaitForWitness(true);
            await Sql("ALTER SYSTEM SET synchronous_standby_names = 'FIRST 1 (crm_wal_witness)'");
            Assert.Equal(true,await Sql("SELECT pg_reload_conf()"));
            using var syncTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!Equals(await Sql("SELECT EXISTS(SELECT FROM pg_stat_replication WHERE application_name='crm_wal_witness' AND sync_state='sync')"),true))
                await Task.Delay(100,syncTimeout.Token);
            await Sql("INSERT INTO public.wal_recovery_fixture VALUES (1,'active')");
            var stop=await ContainerImages.Docker(false,"stop","--time","2",name); Assert.Equal(0,stop.ExitCode);
            await witness.WaitForExitAsync(); witness.Dispose(); witness=null; await WaitForWitness(false);
            Assert.NotEmpty(Directory.GetFiles(walDirectory));
            await using var writer=new NpgsqlConnection(options.ConnectionString); await writer.OpenAsync();
            await using var transaction=await writer.BeginTransactionAsync();
            await using (var change=new NpgsqlCommand("UPDATE public.wal_recovery_fixture SET permission='revoked' WHERE id=1",writer,transaction)) await change.ExecuteNonQueryAsync();
            using var commitTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var commit=transaction.CommitAsync(commitTimeout.Token);
            Assert.NotSame(commit,await Task.WhenAny(commit,Task.Delay(1500,commitTimeout.Token)));
            witness=StartWitness(); await WaitForWitness(true); await commit;
            Assert.Equal("revoked",await Sql("SELECT permission FROM public.wal_recovery_fixture WHERE id=1"));
        }
        finally
        {
            try { await Sql("ALTER SYSTEM RESET synchronous_standby_names"); await Sql("SELECT pg_reload_conf()"); } catch (NpgsqlException) { }
            if (witness is not null)
            {
                await ContainerImages.Docker(false,"rm","--force",name);
                if (!witness.HasExited) await witness.WaitForExitAsync(); witness.Dispose();
            }
            Directory.Delete(walDirectory,true);
        }
    }
}
