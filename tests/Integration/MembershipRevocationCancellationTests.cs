using Integration.Fixtures;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class MembershipRevocationCancellationTests
{
    [Fact]
    public async Task Cancellation_refuses_same_database_after_postmaster_restart()
    {
        await using var f=new MembershipPublicationFixture(stableLocalPort:true);
        await f.InitializeAsync("https://fixture.invalid","admin");
        var localProfile=new NpgsqlConnectionStringBuilder(f.Local.AdminConnectionString){Pooling=false}.ConnectionString;
        async Task<object?> Scalar(string profile,string sql)
        {
            await using var connection=new NpgsqlConnection(profile); await connection.OpenAsync();
            await using var command=new NpgsqlCommand(sql,connection); return await command.ExecuteScalarAsync();
        }
        const string sameStorage="""
            SELECT jsonb_build_array(current_database(),db.oid,system_identifier,id,left(pg_walfile_name(pg_current_wal_lsn()),8))::text
            FROM pg_database db, pg_control_system(), membership_cutover.primary_identity WHERE db.datname=current_database()
            """;
        const string originSql="SELECT encode(membership_cutover.primary_origin(),'hex')";
        var container=f.Local.Container.Id;
        var storage=await Scalar(localProfile,sameStorage);
        var started=await Scalar(localProfile,"SELECT pg_postmaster_start_time()");
        var origin=(string)(await Scalar(localProfile,originSql))!;
        var digest=(string)(await Scalar(localProfile,$"SELECT encode(membership_cutover.publication_digest('{f.Tenant}'),'hex')"))!;
        var op=Guid.NewGuid().ToString("N")+Guid.NewGuid().ToString("N");
        var fields=$"'{f.Stream}','{f.Tenant}',decode('{op}','hex'),decode('{digest}','hex'),decode('{origin}','hex'),sha256(''::bytea),'{f.Target}',1,'https://fixture.invalid','admin'";
        var claim=(Guid)(await Scalar(f.Witness,$"SELECT membership_witness.claim_revoke({fields})"))!;
        var expiry=(string)(await Scalar(localProfile,"SELECT (now()+interval '59 seconds')::text"))!;
        var args=$"'{f.Tenant}','{f.Target}',1,'https://fixture.invalid','admin',decode('{op}','hex'),'{claim}',decode('{digest}','hex'),'{expiry}'";
        await Scalar(f.Registrar,$"SELECT membership_cutover.install_revoke({args},decode('{origin}','hex'))");
        await f.Local.Container.StopAsync();
        await f.Local.Container.StartAsync();
        Assert.Equal(container,f.Local.Container.Id);
        Assert.Equal(storage,await Scalar(localProfile,sameStorage));
        Assert.NotEqual(started,await Scalar(localProfile,"SELECT pg_postmaster_start_time()"));
        Assert.NotEqual(origin,await Scalar(localProfile,originSql));
        Assert.Equal(true,await Scalar(localProfile,$"SELECT expires>clock_timestamp() FROM membership_cutover.revoke_permits WHERE claim='{claim}'"));
        Assert.Equal(MembershipCancellationStatus.Unverified,await MembershipRevokeCancellation.CancelAsync(
            f.LocalRecovery,f.WitnessRecovery,f.Stream,f.Tenant,claim,default));
        var writer=new NpgsqlConnectionStringBuilder(f.Writer){Pooling=false}.ConnectionString;
        var denied=await Assert.ThrowsAsync<PostgresException>(()=>Scalar(writer,$"SELECT membership_cutover.apply_revoke({args})"));
        Assert.Equal("MEMBERSHIP_REVOKE_PERMIT_INVALID",denied.MessageText);
        Assert.Equal("pending",await Scalar(f.WitnessRecovery,$"SELECT terminal FROM membership_witness.cancellation_claim('{f.Stream}','{f.Tenant}','{claim}')"));
        Assert.Equal(0L,await Scalar(localProfile,"SELECT count(*) FROM membership_cutover.cancelled_revokes"));
        Assert.Equal("active",await Scalar(localProfile,$"SELECT status FROM platform.memberships WHERE id='{f.Target}'"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_serializes_with_inflight_apply(bool commitApply)
    {
        await using var f=new MembershipPublicationFixture();
        await f.InitializeAsync("https://fixture.invalid","admin");
        await using var crm=new NpgsqlConnection(f.Local.MigrationConnectionString); await crm.OpenAsync();
        await using var remote=new NpgsqlConnection(f.External.MigrationConnectionString); await remote.OpenAsync();
        await using var writer=new NpgsqlConnection(f.Writer); await writer.OpenAsync();
        var op=Guid.NewGuid().ToString("N")+Guid.NewGuid().ToString("N");
        async Task<object?> Read(NpgsqlConnection db,string sql)
        {
            await using var cmd=new NpgsqlCommand(sql,db); return await cmd.ExecuteScalarAsync();
        }
        var digest=(string)(await Read(crm,$"SELECT encode(membership_cutover.publication_digest('{f.Tenant}'),'hex')"))!;
        var origin=(string)(await Read(crm,"SELECT encode(membership_cutover.primary_origin(),'hex')"))!;
        var fields=$"'{f.Stream}','{f.Tenant}',decode('{op}','hex'),decode('{digest}','hex'),decode('{origin}','hex'),sha256(''::bytea),'{f.Target}',1,'https://fixture.invalid','admin'";
        var claim=(Guid)(await Read(remote,$"SELECT membership_witness.claim_revoke({fields})"))!;
        var expiry=(string)(await Read(crm,"SELECT (now()+interval '50 seconds')::text"))!;
        var args=$"'{f.Tenant}','{f.Target}',1,'https://fixture.invalid','admin',decode('{op}','hex'),'{claim}',decode('{digest}','hex'),'{expiry}'";
        await Read(crm,$"SELECT membership_cutover.install_revoke({args},decode('{origin}','hex'))");
        const string image="/tmp/frozen-prior-to-cancel.dump";
        if (!commitApply) Assert.Equal(0,(await f.Local.Container.ExecAsync(["pg_dump","-U","postgres","-Fc","-f",image,f.Local.DatabaseName])).ExitCode);
        await using var apply=await writer.BeginTransactionAsync();
        await Read(writer,$"SELECT membership_cutover.apply_revoke({args})");
        var operatorProfile=new NpgsqlConnectionStringBuilder(f.LocalRecovery){ApplicationName="cancellation-fixture",Pooling=false}.ConnectionString;
        Task<MembershipCancellationStatus> Cancel(string local,string witness) =>
            MembershipRevokeCancellation.CancelAsync(local,witness,f.Stream,f.Tenant,claim,default);
        var localProxyOptions=new NpgsqlConnectionStringBuilder(operatorProfile){SslMode=SslMode.Disable,Pooling=false};
        await using var localDrop=await PostgresCommitDropProxy.StartAsync(localProxyOptions.Host,localProxyOptions.Port);
        localProxyOptions.Host="127.0.0.1";localProxyOptions.Port=localDrop.Port;
        if (!commitApply) localDrop.DropNextCommitAcknowledgement();
        var cancelling=Cancel(commitApply?operatorProfile:localProxyOptions.ConnectionString,f.WitnessRecovery);
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var blocked=new NpgsqlCommand($"SELECT EXISTS(SELECT FROM pg_stat_activity WHERE {writer.ProcessID}=ANY(pg_blocking_pids(pid)))",crm);
        while (!Equals(true,await blocked.ExecuteScalarAsync(deadline.Token))) await Task.Delay(10,deadline.Token);
        await using var delayedRegistrar=new NpgsqlConnection(f.Registrar);
        await using var delayedConsumer=new NpgsqlConnection(f.Writer);
        async Task<PostgresException> ExpectFence(NpgsqlConnection connection,string command) =>
            await Assert.ThrowsAsync<PostgresException>(()=>Read(connection,command));
        Task<PostgresException>? queuedInstall=null,queuedApply=null;
        if (!commitApply)
        {
            await Task.WhenAll(delayedRegistrar.OpenAsync(),delayedConsumer.OpenAsync());
            queuedInstall=ExpectFence(delayedRegistrar,$"SELECT membership_cutover.install_revoke({args},decode('{origin}','hex'))");
            queuedApply=ExpectFence(delayedConsumer,$"SELECT membership_cutover.apply_revoke({args})");
            await using var waiters=new NpgsqlCommand($"SELECT count(*) FROM pg_locks WHERE locktype='advisory' AND NOT granted AND pid IN ({delayedRegistrar.ProcessID},{delayedConsumer.ProcessID})",crm);
            while (!Equals(2L,await waiters.ExecuteScalarAsync(deadline.Token))) await Task.Delay(10,deadline.Token);
        }
        if(commitApply) await apply.CommitAsync(); else await apply.RollbackAsync();
        Assert.Equal(commitApply?MembershipCancellationStatus.ReceiptExists:MembershipCancellationStatus.Unverified,await cancelling);
        Assert.Equal(commitApply?"inactive":"active",await Read(crm,$"SELECT status FROM platform.memberships WHERE id='{f.Target}'"));
        if (commitApply)
        {
            Assert.Equal(0L,await Read(crm,"SELECT count(*) FROM membership_cutover.cancelled_revokes"));
            Assert.Equal(0L,await Read(remote,"SELECT count(*) FROM membership_witness.revoke_confirmations"));
            var after=(string)(await Read(crm,$"SELECT encode(after_digest,'hex') FROM membership_cutover.revoke_receipts WHERE claim='{claim}'"))!;
            var history=await Read(crm,$"SELECT encode(membership_cutover.history_digest('{f.Tenant}'),'hex')");
            await Read(remote,$"SELECT membership_witness.confirm_revoke('{f.Stream}','{f.Tenant}',decode('{op}','hex'),'{claim}',decode('{digest}','hex'),decode('{after}','hex'),decode('{history}','hex'))");
            await Read(remote,$"SELECT membership_witness.cancel_revoke('{f.Stream}','{f.Tenant}','{claim}',decode('{op}','hex'),decode('{digest}','hex'),decode('{origin}','hex'),decode(repeat('ff',32),'hex'))");
            Assert.Equal(false,await Read(remote,$"SELECT cancelled FROM membership_witness.revoke_confirmations WHERE claim='{claim}'"));
            Assert.Equal(MembershipCancellationStatus.WitnessConfirmed,await Cancel(operatorProfile,f.WitnessRecovery));
            return;
        }
        Assert.Equal("MEMBERSHIP_REVOKE_FENCED",(await queuedInstall!).MessageText);
        Assert.Equal("MEMBERSHIP_REVOKE_FENCED",(await queuedApply!).MessageText);
        Assert.True(localDrop.DroppedCommit);
        const string clone="pre_cancel_clone";
        Assert.Equal(0,(await f.Local.Container.ExecAsync(["createdb","-U","postgres",clone])).ExitCode);
        Assert.Equal(0,(await f.Local.Container.ExecAsync(["pg_restore","--exit-on-error","-U","postgres","-d",clone,image])).ExitCode);
        var cloneOperator=new NpgsqlConnectionStringBuilder(f.LocalRecovery){Database=clone}.ConnectionString;
        Assert.Equal(MembershipCancellationStatus.Unverified,await Cancel(cloneOperator,f.WitnessRecovery));
        await using var cloneWriter=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(f.Writer){Database=clone}.ConnectionString);
        await cloneWriter.OpenAsync();
        var stalePermit=await Assert.ThrowsAsync<PostgresException>(()=>Read(cloneWriter,$"SELECT membership_cutover.apply_revoke({args})"));
        Assert.Equal("MEMBERSHIP_REVOKE_PERMIT_INVALID",stalePermit.MessageText);
        Assert.Equal(1L,await Read(crm,"SELECT count(*) FROM membership_cutover.cancelled_revokes"));
        Assert.Equal(0L,await Read(remote,"SELECT count(*) FROM membership_witness.revoke_confirmations"));
        var options=new NpgsqlConnectionStringBuilder(f.WitnessRecovery){SslMode=SslMode.Disable,Pooling=false};
        await using(var lost=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port))
        {
            options.Host="127.0.0.1";options.Port=lost.Port;lost.DropNextCommitAcknowledgement();
            Assert.Equal(MembershipCancellationStatus.Unverified,await Cancel(operatorProfile,options.ConnectionString));
            Assert.True(lost.DroppedCommit);
        }
        Assert.Equal(MembershipCancellationStatus.Cancelled,await Cancel(operatorProfile,f.WitnessRecovery));
        Assert.Equal(MembershipCancellationStatus.Unverified,await Cancel(cloneOperator,f.WitnessRecovery));
        Assert.Equal(true,await Read(remote,$"SELECT cancelled FROM membership_witness.revoke_confirmations WHERE claim='{claim}'"));
        await Read(remote,$"SELECT membership_witness.confirm_revoke('{f.Stream}','{f.Tenant}',decode('{op}','hex'),'{claim}',decode('{digest}','hex'),decode(repeat('03',32),'hex'),sha256(''::bytea))");
        Assert.Equal(true,await Read(remote,$"SELECT cancelled FROM membership_witness.revoke_confirmations WHERE claim='{claim}'"));
        var delayedInstall=await Assert.ThrowsAsync<PostgresException>(()=>Read(crm,$"SELECT membership_cutover.install_revoke({args},decode('{origin}','hex'))"));
        var delayedApply=await Assert.ThrowsAsync<PostgresException>(()=>Read(writer,$"SELECT membership_cutover.apply_revoke({args})"));
        Assert.Equal("MEMBERSHIP_REVOKE_FENCED",delayedInstall.MessageText);
        Assert.Equal("MEMBERSHIP_REVOKE_FENCED",delayedApply.MessageText);
        var head=(string)(await Read(crm,$"SELECT encode(membership_cutover.publication_digest('{f.Tenant}'),'hex')"))!;
        Assert.NotEqual(digest,head);
        Assert.Equal(1L,await MembershipHistory.ReconcileAsync(f.Registrar,f.Witness,f.Tenant,f.Stream,default));
        var ledger=await Read(crm,$"SELECT encode(membership_cutover.history_digest('{f.Tenant}'),'hex')");
        var nextOp=Guid.NewGuid().ToString("N")+Guid.NewGuid().ToString("N");
        Assert.Equal(DBNull.Value,await Read(remote,$"SELECT membership_witness.claim_revoke({fields.Replace(op,nextOp)})"));
        Assert.IsType<Guid>(await Read(remote,$"SELECT membership_witness.claim_revoke({fields.Replace(op,nextOp).Replace(digest,head).Replace("sha256(''::bytea)",$"decode('{ledger}','hex')")})"));
        Assert.Equal(0L,await Read(crm,"SELECT count(*) FROM audit.entries WHERE action='membership.updated'"));

    }
}
