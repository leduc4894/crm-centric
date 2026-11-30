using Integration.Fixtures;
using Npgsql;
using Platform.Api.Identity;
using Xunit;

namespace Integration;

public sealed class MembershipRevocationPublicationTests
{
    [Fact]
    public async Task Concurrent_unmatched_permit_blocks_claim_and_membership_effect()
    {
        const string issuer="https://fixture.invalid";
        await using var f=new MembershipPublicationFixture();
        await f.InitializeAsync(issuer,"admin");
        await using var owner=new NpgsqlConnection(f.Local.MigrationConnectionString);
        await owner.OpenAsync();
        await using var witness=new NpgsqlConnection(f.External.MigrationConnectionString);
        await witness.OpenAsync();
        var request=new MembershipRevokeRequest(f.Tenant,f.Target,1,Guid.NewGuid());
        var peer=new byte[32];
        var user=new MembershipAuthorityUser(issuer,"admin","session",DateTimeOffset.UtcNow.AddSeconds(60),"fixture");
        async Task<MembershipPublicationStatus> Attempt()
        {
            var lease=new MembershipAuthorityChallenge(user,peer,request.Digest(),user.ExpiresAt);
            return (await MembershipRevokePublication.PublishAsync(f.Registrar,f.Writer,f.Witness,f.Stream,request,
                user,peer,lease,lease.Challenge,default)).Status;
        }
        await using var holder=new NpgsqlConnection(f.Local.MigrationConnectionString);
        await holder.OpenAsync();
        await using var tx=await holder.BeginTransactionAsync();
        await PostgresFixture.ExecuteAsync(holder,$"""
            SELECT membership_cutover.install_revoke('{f.Tenant}','{f.Second}',1,'{issuer}','admin',sha256('orphan'::bytea),
                gen_random_uuid(),membership_cutover.publication_digest('{f.Tenant}'),now()+interval '50 seconds',membership_cutover.primary_origin())
            """);
        var concurrent=Attempt();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var blocked=new NpgsqlCommand($"SELECT EXISTS(SELECT FROM pg_stat_activity WHERE {holder.ProcessID}=ANY(pg_blocking_pids(pid)))",owner);
        while (!Equals(true,await blocked.ExecuteScalarAsync(timeout.Token))) await Task.Delay(15,timeout.Token);
        await tx.CommitAsync();
        Assert.Equal(MembershipPublicationStatus.Unverified,await concurrent);
        Assert.Equal(MembershipPublicationStatus.Unverified,await Attempt());
        await using var claims=new NpgsqlCommand("SELECT count(*) FROM membership_witness.revoke_claims",witness);
        Assert.Equal(0L,await claims.ExecuteScalarAsync());
        await using var status=new NpgsqlCommand($"SELECT status FROM platform.memberships WHERE id='{f.Target}'",owner);
        Assert.Equal("active",await status.ExecuteScalarAsync());
        await using var audit=new NpgsqlCommand("SELECT count(*) FROM audit.entries WHERE action='membership.updated'",owner);
        Assert.Equal(0L,await audit.ExecuteScalarAsync());

        // Model a restored in-progress marker and invoke both SQL mutation entry points directly.
        await PostgresFixture.ExecuteAsync(owner,$"""
            INSERT INTO membership_cutover.revoke_in_progress VALUES(pg_current_xact_id(),'{f.Tenant}','{f.Target}',1)
            """);
        var args=$"'{f.Tenant}','{f.Target}',1,'{issuer}','admin',sha256('intent'::bytea),gen_random_uuid(),membership_cutover.publication_digest('{f.Tenant}'),now()+interval '20 seconds'";
        await PostgresFixture.ExecuteAsync(owner,"DELETE FROM membership_cutover.revoke_permits");
        foreach (var call in new[] {
            $"membership_cutover.install_revoke({args},membership_cutover.primary_origin())",
            $"membership_cutover.apply_revoke({args})" })
        {
            var rejected=await Assert.ThrowsAsync<PostgresException>(()=>PostgresFixture.ExecuteAsync(owner,"SELECT "+call));
            Assert.Equal("MEMBERSHIP_REVOKE_UNVERIFIED",rejected.MessageText);
        }
        Assert.Equal(MembershipPublicationStatus.Unverified,await Attempt());
        Assert.Equal(0L,await claims.ExecuteScalarAsync());
        Assert.Equal("active",await status.ExecuteScalarAsync());
        Assert.Equal(0L,await audit.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Frozen_membership_revoke_requires_independent_publication()
    {
        const string issuer="https://test.invalid";
        await using var fixture=new MembershipPublicationFixture();
        await fixture.InitializeAsync(issuer,"admin");
        var request=new MembershipRevokeRequest(fixture.Tenant,fixture.Target,1,Guid.NewGuid());
        var user=new MembershipAuthorityUser(issuer,"admin","session",DateTimeOffset.UtcNow.AddSeconds(60),"fixture");
        var peer=System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        async Task<bool> Publish(MembershipRevokeRequest requested,string? registrar=null,MembershipAuthorityUser? principal=null,string? writer=null,string? witness=null)
        {
            var authenticated=principal??user;
            var challenge=new MembershipAuthorityChallenge(authenticated,peer,requested.Digest(),authenticated.ExpiresAt);
            var result=await MembershipRevokePublication.PublishAsync(registrar??fixture.Registrar,writer??fixture.Writer,witness??fixture.Witness,
                fixture.Stream,requested,authenticated,peer,challenge,challenge.Challenge,default);
            return result.Status==MembershipPublicationStatus.Confirmed;
        }
        await using var legacy=new NpgsqlConnection(fixture.Local.ApplicationConnectionString); await legacy.OpenAsync();
        await using (var tx=await legacy.BeginTransactionAsync())
        {
            await PostgresFixture.ExecuteAsync(legacy,$"SET LOCAL crm.tenant_id='{fixture.Tenant}'");
            var denied=await Assert.ThrowsAsync<PostgresException>(()=>PostgresFixture.ExecuteAsync(legacy,
                $"SELECT platform.update_membership('{fixture.Tenant}','{fixture.Target}',1,NULL,'inactive','{issuer}','admin','fixture')"));
            Assert.Equal("MEMBERSHIP_CUTOVER_FROZEN",denied.MessageText);
            await tx.RollbackAsync();
        }
        await using var consumer=new NpgsqlConnection(fixture.Writer); await consumer.OpenAsync();
        await using var digestOwner=new NpgsqlConnection(fixture.Local.MigrationConnectionString);
        await digestOwner.OpenAsync();
        await using var getDigest=new NpgsqlCommand($"SELECT encode(membership_cutover.digest('{fixture.Tenant}'),'hex')",digestOwner);
        var actualDigest=(string)(await getDigest.ExecuteScalarAsync())!;
        var guessed=$"('{fixture.Tenant}','{fixture.Target}',1,'{issuer}','admin',decode(repeat('01',32),'hex'),gen_random_uuid(),decode('{actualDigest}','hex'),now()+interval '5 seconds')";
        var noInstall=await Assert.ThrowsAsync<PostgresException>(()=>PostgresFixture.ExecuteAsync(consumer,"SELECT membership_cutover.install_revoke"+guessed[..^1]+",decode(repeat('03',32),'hex'))"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,noInstall.SqlState);
        var noPermit=await Assert.ThrowsAsync<PostgresException>(()=>PostgresFixture.ExecuteAsync(consumer,"SELECT membership_cutover.apply_revoke"+guessed));
        Assert.Equal("MEMBERSHIP_REVOKE_PERMIT_INVALID",noPermit.MessageText);
        Assert.False(await Publish(request,fixture.Local.ApplicationConnectionString));
        Assert.False(await Publish(request with { Tenant=Guid.NewGuid() }));
        const string backup="/tmp/membership-prior.dump";
        Assert.Equal(0,(await fixture.Local.Container.ExecAsync(["pg_dump","-U","postgres","-Fc","-f",backup,fixture.Local.DatabaseName])).ExitCode);
        const string clone="stale_membership";
        Assert.Equal(0,(await fixture.Local.Container.ExecAsync(["createdb","-U","postgres",clone])).ExitCode);
        Assert.Equal(0,(await fixture.Local.Container.ExecAsync(["pg_restore","--exit-on-error","-U","postgres","-d",clone,backup])).ExitCode);
        var stale=new NpgsqlConnectionStringBuilder(fixture.Registrar){Database=clone}.ConnectionString;
        var restoredOwner=new NpgsqlConnectionStringBuilder(fixture.Local.MigrationConnectionString){Database=clone}.ConnectionString;
        Task<bool> VerifyRestore()=>Platform.Infrastructure.Persistence.MembershipBaseline.CheckAsync(restoredOwner,
            fixture.External.MigrationConnectionString,fixture.Tenant,fixture.Stream,false,default);
        async Task<long?> Latest(string profile) => await Platform.Infrastructure.Persistence.MembershipHistory.ReconcileAsync(
            profile,fixture.Witness,fixture.Tenant,fixture.Stream,default);
        Assert.Equal(0L,await Latest(restoredOwner));
        Assert.True(await VerifyRestore());
        await using var external=new NpgsqlConnection(fixture.External.MigrationConnectionString); await external.OpenAsync();
        await PostgresFixture.ExecuteAsync(external,"""
            CREATE FUNCTION membership_witness.fixture_refuse_confirmation() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'fixture confirmation unavailable'; END $$;
            CREATE TRIGGER fixture_refuse BEFORE INSERT ON membership_witness.revoke_confirmations
                FOR EACH ROW EXECUTE FUNCTION membership_witness.fixture_refuse_confirmation();
            """);
        var options=new NpgsqlConnectionStringBuilder(fixture.Writer){SslMode=SslMode.Disable,Pooling=false};
        await using (var drop=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port))
        {
            options.Host="127.0.0.1"; options.Port=drop.Port; drop.DropNextCommitAcknowledgement();
            Assert.False(await Publish(request,writer:options.ConnectionString));
            Assert.True(drop.DroppedCommit);
        }
        Assert.Null(await Latest(restoredOwner));
        Assert.Null(await Latest(fixture.Registrar));
        Assert.False(await VerifyRestore()); // pending claim supersedes baseline-only verification
        Assert.False(await Publish(request)); // local receipt survives, confirmation is still unavailable
        await using var privileged=new NpgsqlConnection(fixture.Local.MigrationConnectionString); await privileged.OpenAsync();
        await using var localCount=new NpgsqlCommand("SELECT count(*) FROM membership_cutover.revoke_receipts WHERE after_digest IS NOT NULL",privileged);
        Assert.Equal(1L,await localCount.ExecuteScalarAsync());
        var second=new MembershipRevokeRequest(fixture.Tenant,fixture.Second,1,Guid.NewGuid());
        Assert.False(await Publish(second));
        await PostgresFixture.ExecuteAsync(external,"DROP TRIGGER fixture_refuse ON membership_witness.revoke_confirmations");
        Assert.True(await Publish(request));
        Assert.True(await Publish(request));
        Assert.Null(await Latest(restoredOwner));
        Assert.Equal(1L,await Latest(fixture.Registrar));
        Assert.False(await VerifyRestore()); // even the exact original frozen snapshot is now stale
        var formerAdmin=user with { Subject="victim",TokenFingerprint="other-browser" };
        var staleWriter=new NpgsqlConnectionStringBuilder(fixture.Writer){Database=clone}.ConnectionString;
        Assert.False(await Publish(second,stale,formerAdmin,staleWriter));
        Assert.False(await Publish(request,stale,writer:staleWriter));
        await using var staleOwner=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fixture.Local.MigrationConnectionString){Database=clone}.ConnectionString);
        await staleOwner.OpenAsync();
        await using var checkStale=new NpgsqlCommand($"SELECT status FROM platform.memberships WHERE id='{fixture.Second}'",staleOwner);
        Assert.Equal("active",await checkStale.ExecuteScalarAsync());
        var concurrent=await Task.WhenAll(Publish(second),Publish(second));
        Assert.Contains(true,concurrent);
        await using var countClaims=new NpgsqlCommand("SELECT count(*) FROM membership_witness.revoke_claims",external);
        Assert.Equal(2L,await countClaims.ExecuteScalarAsync());
        await using var countConfirmations=new NpgsqlCommand("SELECT count(*) FROM membership_witness.revoke_confirmations",external);
        Assert.Equal(2L,await countConfirmations.ExecuteScalarAsync());
        await using var owner=new NpgsqlConnection(fixture.Local.MigrationConnectionString); await owner.OpenAsync();
        await using var outcome=new NpgsqlCommand($"SELECT count(*) FROM platform.memberships WHERE id='{fixture.Target}' AND status='inactive' AND version=2",owner);
        Assert.Equal(1L,await outcome.ExecuteScalarAsync());
        Assert.Equal(2L,await Latest(fixture.Registrar));
        foreach (var change in new[] {
            ("target=gen_random_uuid()", $"target='{fixture.Target}'"),
            ("prior_version=9", "prior_version=1"),
            ("actor_issuer='changed'", $"actor_issuer='{issuer}'"),
            ("actor_subject='changed'", "actor_subject='admin'") })
        {
            // The second receipt remains intact while we change and restore the first.
            var key=$" WHERE operation=(SELECT operation FROM membership_cutover.revoke_receipts WHERE target<>'{fixture.Second}')";
            await PostgresFixture.ExecuteAsync(owner,"UPDATE membership_cutover.revoke_receipts SET "+change.Item1+key);
            Assert.Null(await Latest(fixture.Registrar));
            await PostgresFixture.ExecuteAsync(owner,"UPDATE membership_cutover.revoke_receipts SET "+change.Item2+key);
            Assert.Equal(2L,await Latest(fixture.Registrar));
        }
        // Missing history must deny even when the restored tenant rows and latest receipt match.
        await PostgresFixture.ExecuteAsync(owner,$"DELETE FROM membership_cutover.revoke_receipts WHERE target='{fixture.Target}'");
        Assert.Null(await Latest(fixture.Registrar));
        Assert.False(await Publish(second));
        Assert.False(await Publish(new MembershipRevokeRequest(fixture.Tenant,fixture.Third,1,Guid.NewGuid())));
        Assert.Equal(2L,await countClaims.ExecuteScalarAsync());
        await fixture.External.Container.StopAsync();
        Assert.False(await Publish(second));
        Assert.Equal(1L,await outcome.ExecuteScalarAsync());
    }
}
