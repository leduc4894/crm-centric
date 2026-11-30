using Integration.Fixtures;
using Npgsql;
using Platform.Api.Identity;
using Xunit;

namespace Integration;

public sealed class MembershipRevocationPublicationTests
{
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
