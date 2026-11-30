using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Api.Identity;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration.Fixtures;

internal sealed class MembershipPublicationFixture(bool stableLocalPort=false) : IAsyncDisposable
{
    internal readonly PostgresFixture Local=new(stableHostPort:stableLocalPort,durableCommits:true);
    internal readonly PostgresFixture External=new(durableCommits:true);
    internal Guid Tenant { get; }=Guid.NewGuid();
    internal Guid Target { get; }=Guid.NewGuid();
    internal Guid Third { get; }=Guid.NewGuid();
    internal Guid Second { get; }=Guid.NewGuid();
    internal Guid Stream { get; private set; }
    internal string Registrar { get; private set; }="";
    internal string Writer { get; private set; }="";
    internal string LocalRecovery { get; private set; }="";
    internal string WitnessRecovery { get; private set; }="";
    internal string Witness => External.ApplicationConnectionString;

    internal async Task InitializeAsync(string issuer,string actor)
    {
        await Task.WhenAll(Local.InitializeAsync(),External.InitializeAsync());
        await using var owner=new NpgsqlConnection(Local.MigrationConnectionString);
        await using var installer=new NpgsqlConnection(External.MigrationConnectionString);
        await Task.WhenAll(owner.OpenAsync(),installer.OpenAsync());
        await using var ctx=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        await ctx.Database.MigrateAsync();
        await DatabaseRoleGrants.ApplyAsync(owner,Local.ApplicationRole,default);
        async Task Install(NpgsqlConnection db,string file) => await PostgresFixture.ExecuteAsync(db,
            await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/recovery",file)));
        await Install(owner,"membership-cutover-freeze.sql");
        await Install(owner,"membership-baseline.sql");
        await Install(owner,"membership-revoke.sql");
        await Install(installer,"membership-baseline-witness.sql");
        await Install(installer,"membership-revoke-witness.sql");
        var witnessRole=PostgresFixture.Quote(External.ApplicationRole);
        await PostgresFixture.ExecuteAsync(installer,$"""
            GRANT USAGE ON SCHEMA membership_witness TO {witnessRole};
            GRANT EXECUTE ON FUNCTION membership_witness.claim_revoke(uuid,uuid,bytea,bytea,bytea,bytea,uuid,bigint,text,text),
              membership_witness.verify_history(uuid,uuid,bytea,bytea),
              membership_witness.confirm_revoke(uuid,uuid,bytea,uuid,bytea,bytea,bytea),
              membership_witness.revoke_observed(uuid,uuid,bytea,uuid,bytea,bytea) TO {witnessRole}
            """);
        await using var admin=new NpgsqlConnection(Local.AdminConnectionString); await admin.OpenAsync();
        var password=Guid.NewGuid().ToString("N");
        var registrarPassword=Guid.NewGuid().ToString("N");
        await PostgresFixture.ExecuteAsync(admin,$"""
            CREATE ROLE fixture_revoke_writer LOGIN PASSWORD '{password}';
            CREATE ROLE fixture_revoke_registrar LOGIN PASSWORD '{registrarPassword}';
            GRANT CONNECT ON DATABASE {PostgresFixture.Quote(Local.DatabaseName)} TO fixture_revoke_writer,fixture_revoke_registrar;
            GRANT USAGE ON SCHEMA membership_cutover TO fixture_revoke_writer,fixture_revoke_registrar;
            GRANT EXECUTE ON FUNCTION membership_cutover.apply_revoke(uuid,uuid,bigint,text,text,bytea,uuid,bytea,timestamptz) TO fixture_revoke_writer;
            GRANT EXECUTE ON FUNCTION membership_cutover.install_revoke(uuid,uuid,bigint,text,text,bytea,uuid,bytea,timestamptz,bytea),
              membership_cutover.recovery_snapshot(uuid),membership_cutover.revoke_state(uuid,uuid,bigint,text,text,bytea),
              membership_cutover.revoke_observed(uuid,bytea,uuid,bytea) TO fixture_revoke_registrar
            """);
        Registrar=new NpgsqlConnectionStringBuilder(Local.ApplicationConnectionString){Username="fixture_revoke_registrar",Password=registrarPassword}.ConnectionString;
        Writer=new NpgsqlConnectionStringBuilder(Local.ApplicationConnectionString){Username="fixture_revoke_writer",Password=password}.ConnectionString;
        async Task<string> RecoveryProfile(PostgresFixture fixture,string schema,string functions)
        {
            var credential=Guid.NewGuid().ToString("N");
            await using var db=new NpgsqlConnection(fixture.AdminConnectionString); await db.OpenAsync();
            await PostgresFixture.ExecuteAsync(db,$"""
                CREATE ROLE fixture_fence_operator LOGIN PASSWORD '{credential}';
                GRANT CONNECT ON DATABASE {PostgresFixture.Quote(fixture.DatabaseName)} TO fixture_fence_operator;
                GRANT USAGE ON SCHEMA {schema} TO fixture_fence_operator;
                GRANT EXECUTE ON FUNCTION {functions} TO fixture_fence_operator
                """);
            return new NpgsqlConnectionStringBuilder(fixture.ApplicationConnectionString){Username="fixture_fence_operator",Password=credential}.ConnectionString;
        }
        LocalRecovery=await RecoveryProfile(Local,"membership_cutover",
            "membership_cutover.fence_revoke(uuid,bytea,uuid,bytea,bytea),membership_cutover.fenced_revoke_digest(uuid,bytea,uuid,bytea,bytea)");
        WitnessRecovery=await RecoveryProfile(External,"membership_witness",
            "membership_witness.cancellation_claim(uuid,uuid,uuid),membership_witness.cancel_revoke(uuid,uuid,uuid,bytea,bytea,bytea,bytea)");
        await using var seed=new NpgsqlCommand("""
            WITH t AS (INSERT INTO platform.tenants VALUES ($1,'Fixture','active',now()) RETURNING id)
            INSERT INTO platform.memberships
            SELECT id,gen_random_uuid(),$2,$3,'admin','active',1 FROM t
            UNION ALL SELECT $1,$4,$2,'victim','admin','active',1
            UNION ALL SELECT $1,$5,$2,'other','agent','active',1
            UNION ALL SELECT $1,$6,$2,'third','agent','active',1
            """,owner);
        foreach(var value in new object[]{Tenant,issuer,actor,Target,Second,Third}) seed.Parameters.Add(new NpgsqlParameter{Value=value});
        await seed.ExecuteNonQueryAsync();
        await using var staff=new NpgsqlCommand("INSERT INTO platform.staff_bindings VALUES ($1,$2,'active','fixture'),($1,'victim','active','fixture')",owner);
        staff.Parameters.Add(new NpgsqlParameter{Value=issuer}); staff.Parameters.Add(new NpgsqlParameter{Value=actor});
        await staff.ExecuteNonQueryAsync();
        await PostgresFixture.ExecuteAsync(owner,$"SELECT membership_cutover.freeze('{Tenant}')");
        await using var id=new NpgsqlCommand("SELECT id FROM membership_witness.identity",installer);
        Stream=(Guid)(await id.ExecuteScalarAsync())!;
        var verified=await MembershipBaseline.CheckAsync(Local.MigrationConnectionString,External.MigrationConnectionString,Tenant,Stream,true,default);
        if (!verified)
        {
            // Flush any later WAL generated by database setup before the read-only baseline check.
            await PostgresFixture.ExecuteAsync(installer,"SELECT pg_logical_emit_message(false,'fixture_enrollment_barrier',''::text,true)");
            Assert.True(await MembershipBaseline.CheckAsync(Local.MigrationConnectionString,External.MigrationConnectionString,Tenant,Stream,false,default));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await External.DisposeAsync();
        await Local.DisposeAsync();
    }
}
