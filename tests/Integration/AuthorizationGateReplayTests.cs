using System.Data;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Integration;
using Platform.Api.Integration;
using Xunit;

namespace Integration;

public sealed class AuthorizationGateReplayTests : IAsyncLifetime
{
    private readonly PostgresFixture db=new(durableCommits:true);
    private readonly Guid tenant=Guid.NewGuid(),other=Guid.NewGuid(),installation=Guid.NewGuid(),otherInstallation=Guid.NewGuid(),generation=Guid.NewGuid();
    private NpgsqlConnection owner=null!;
    private PlatformDbContext context=null!;
    public async Task InitializeAsync()
    {
        await db.InitializeAsync(); owner=new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        context=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        await context.Database.MigrateAsync();
        foreach (var (id,installationId) in new[] { (tenant,installation),(other,otherInstallation) })
        {
            await Exec(owner,"SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','correlation')",id);
            await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",id.ToString());
            await Exec(owner,"INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://example.test/manifest','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)",id,installationId,Guid.NewGuid(),Guid.NewGuid());
        }
        await DatabaseRoleGrants.ApplyAsync(owner,db.ApplicationRole,default);
    }
    public async Task DisposeAsync() { await context.DisposeAsync(); await owner.DisposeAsync(); await db.DisposeAsync(); }
    private static async Task<object?> Exec(NpgsqlConnection c,string sql,params object[] args)
    {
        await using var command=new NpgsqlCommand(sql,c);
        foreach (var arg in args) command.Parameters.AddWithValue(arg);
        return await command.ExecuteScalarAsync();
    }
    private Task<object?> Reserve(NpgsqlConnection c,Guid tenant,Guid receiver,Guid check,DateTime expires,DateTime? notBefore=null) =>
        Exec(c,"SELECT retain_until FROM platform.reserve_integration_authorization_check_v2($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)",tenant,tenant==other ? otherInstallation : installation,generation,receiver,check,Guid.NewGuid(),"demo.send.v1",new byte[32],new byte[32],notBefore ?? DateTime.UnixEpoch,expires,Guid.NewGuid());

    [Fact]
    public async Task Active_storage_requires_current_health_approval_and_matching_credential()
    {
        Assert.Equal(2L,await Exec(owner,"SELECT count(*) FROM information_schema.columns WHERE table_schema='platform' AND table_name='installations' AND column_name IN ('last_health_at','active_generation_id')"));
        Assert.Equal(true,await Exec(owner,"SELECT pg_get_constraintdef(oid) LIKE '%active%' AND pg_get_constraintdef(oid) LIKE '%degraded%' FROM pg_constraint WHERE conrelid='platform.installations'::regclass AND conname='installations_phase_check'"));
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        var invalid=await Assert.ThrowsAsync<PostgresException>(() => Exec(owner,"UPDATE platform.installations SET phase='active' WHERE tenant_id=$1 AND id=$2",tenant,installation));
        Assert.Equal(PostgresErrorCodes.CheckViolation,invalid.SqlState);
        Assert.Equal("pending_manifest",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
    }

    [Fact]
    public async Task Active_action_actor_lookup_is_not_available_to_the_application_role()
    {
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        var error=await Assert.ThrowsAsync<PostgresException>(() => Exec(app,"SELECT * FROM platform.get_installation_action_actor($1,$2,$3)",tenant,installation,generation));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);
        var trustError=await Assert.ThrowsAsync<PostgresException>(() => Exec(app,"SELECT * FROM platform.gate_lock_installation_trust()"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,trustError.SqlState);
    }

    [Fact]
    public async Task Gate_role_has_only_narrow_capabilities_and_rejects_table_privilege_drift()
    {
        var role="gate_"+Guid.NewGuid().ToString("N"); var password=Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(db.AdminConnectionString); await admin.OpenAsync();
        await Exec(admin,$"CREATE ROLE {PostgresFixture.Quote(role)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS");
        await Exec(admin,$"GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(role)}");
        await Exec(admin,$"ALTER ROLE {PostgresFixture.Quote(role)} SET log_parameter_max_length='0'; ALTER ROLE {PostgresFixture.Quote(role)} SET log_parameter_max_length_on_error='0'");
        var provision=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--integration-gate-role",role]);
        Assert.Equal(0,provision.ExitCode);
        var options=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=role,Password=password,Pooling=false };
        await using var gate=new NpgsqlConnection(options.ConnectionString); await gate.OpenAsync();
        await DatabaseRoleGrants.ValidateIntegrationGateRuntimeSelfAsync(gate,role,db.ApplicationRole,default);
        Assert.Equal(true,await Exec(gate,"SELECT platform.gate_sensitive_logging_safe()"));
        var denied=await Assert.ThrowsAsync<PostgresException>(() => Exec(gate,"SELECT count(*) FROM platform.installations"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
        Assert.Null(await Exec(gate,"SELECT * FROM platform.get_installation_action_actor($1,$2,$3)",tenant,installation,generation));
        await Exec(admin,$"ALTER ROLE {PostgresFixture.Quote(role)} SET log_parameter_max_length='32'");
        await gate.CloseAsync(); await gate.OpenAsync();
        Assert.Equal(false,await Exec(gate,"SELECT platform.gate_sensitive_logging_safe()"));
        await Exec(owner,$"GRANT SELECT ON platform.installations TO {PostgresFixture.Quote(role)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateIntegrationGateRuntimeSelfAsync(gate,role,db.ApplicationRole,default));
    }

    [Fact]
    public async Task Vault_and_postgres_reservations_bind_the_same_request_and_fail_closed()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync();
        using var store=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateReplayWriterAsync(),allowInsecureLoopback:true);
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid(); const string rawToken="abc.def.ghi";
        var input=new AuthorizationGateInput(check,Guid.NewGuid(),"demo.send.v1",new Uri("https://module.example/action"),new string('a',64),rawToken);
        var token=new VerifiedIntegrationActionToken("https://issuer.example","client","https://module.example",DateTimeOffset.UtcNow.AddMinutes(2),null,[],ImmutableArray.CreateRange(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))));
        var binding=new ResolvedIntegrationReceiver(1,receiver,tenant,installation,generation,[],DateTimeOffset.UtcNow.AddMinutes(1));
        var evidence=await store.ReserveAuthorizationCheckWithTimeAsync(receiver,check,default); Assert.NotNull(evidence);
        await using (var tx=await owner.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var result=await IntegrationAuthorizationReservation.ReserveAsync(owner,tx,binding,input,token,evidence,Guid.NewGuid(),default);
            Assert.NotNull(result); await tx.CommitAsync(); Assert.True(evidence.IsFreshForCommit(DateTimeOffset.UtcNow));
        }
        Assert.Null(await store.ReserveAuthorizationCheckWithTimeAsync(receiver,check,default));
        var otherCheck=Guid.NewGuid(); var otherEvidence=await store.ReserveAuthorizationCheckWithTimeAsync(receiver,otherCheck,default); Assert.NotNull(otherEvidence);
        await using (var tx=await owner.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var result=await IntegrationAuthorizationReservation.ReserveAsync(owner,tx,binding,input with { CheckId=otherCheck,Token="different.token.value" },token,otherEvidence,Guid.NewGuid(),default);
            Assert.Null(result); await tx.RollbackAsync();
        }
        Assert.Null(await store.ReserveAuthorizationCheckWithTimeAsync(receiver,otherCheck,default));
    }

    [Fact]
    public async Task Vault_reservation_survives_restoring_an_older_postgres_backup()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync();
        using var store=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateReplayWriterAsync(),allowInsecureLoopback:true);
        var backup="/tmp/crm-replay-"+Guid.NewGuid().ToString("N")+".dump";
        var dump=await db.Container.ExecAsync(["pg_dump","-U","postgres","-d",db.DatabaseName,"-Fc","-f",backup]);
        Assert.Equal(0,dump.ExitCode);
        var epoch=Guid.NewGuid(); await vault.SetRecoveryBarrierAsync(epoch,"open");
        using var controller=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
        using var barrierReader=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateRecoveryReaderAsync(),allowInsecureLoopback:true);
        Assert.True(await barrierReader.RecoveryBarrierMatchesAsync(epoch,1,default));
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid(); const string rawToken="abc.def.ghi";
        var input=new AuthorizationGateInput(check,Guid.NewGuid(),"demo.send.v1",new Uri("https://module.example/action"),new string('a',64),rawToken);
        var token=new VerifiedIntegrationActionToken("https://issuer.example","client","https://module.example",DateTimeOffset.UtcNow.AddMinutes(2),null,[],ImmutableArray.CreateRange(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))));
        var binding=new ResolvedIntegrationReceiver(1,receiver,tenant,installation,generation,[],DateTimeOffset.UtcNow.AddMinutes(1));
        var evidence=await store.ReserveAuthorizationCheckWithTimeAsync(receiver,check,default); Assert.NotNull(evidence);
        await using (var tx=await owner.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            Assert.NotNull(await IntegrationAuthorizationReservation.ReserveAsync(owner,tx,binding,input,token,evidence,Guid.NewGuid(),default));
            await tx.CommitAsync();
        }
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        await Exec(owner,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
        Assert.Equal("inactive",await Exec(owner,"SELECT status FROM platform.memberships WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant));
        var restored=false;
        Assert.False(await IntegrationRecoveryController.RestoreAsync(controller,Guid.NewGuid(),1,_ => { restored=true; return Task.CompletedTask; },default));
        Assert.False(restored);
        var started=System.Diagnostics.Stopwatch.StartNew();
        Assert.True(await IntegrationRecoveryController.RestoreAsync(controller,epoch,1,async ct => {
            Assert.False(await barrierReader.RecoveryBarrierMatchesAsync(epoch,1,ct));
            Assert.True(started.Elapsed>=TimeSpan.FromSeconds(6));
            await owner.CloseAsync(); NpgsqlConnection.ClearAllPools();
            var drop=await db.Container.ExecAsync(["dropdb","-U","postgres","--force",db.DatabaseName]); Assert.Equal(0,drop.ExitCode);
            var create=await db.Container.ExecAsync(["createdb","-U","postgres",db.DatabaseName]); Assert.Equal(0,create.ExitCode);
            var restore=await db.Container.ExecAsync(["pg_restore","-U","postgres","-d",db.DatabaseName,"--exit-on-error",backup]); Assert.Equal(0,restore.ExitCode);
            restored=true;
        },default));
        Assert.True(restored); Assert.False(await barrierReader.RecoveryBarrierMatchesAsync(epoch,1,default));
        await owner.OpenAsync(); await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.integration_authorization_checks WHERE receiver_id=$1 AND check_id=$2",receiver,check));
        Assert.Equal("active",await Exec(owner,"SELECT status FROM platform.memberships WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant));
        Assert.Null(await store.ReserveAuthorizationCheckWithTimeAsync(receiver,check,default));
        Assert.NotNull(await store.ReserveAuthorizationCheckWithTimeAsync(receiver,Guid.NewGuid(),default));
    }

    [Fact]
    public async Task Lost_postgres_commit_ack_after_vault_reservation_cannot_replay()
    {
        await using var vault=new VaultFixture(); await vault.StartAsync();
        using var store=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateReplayWriterAsync(),allowInsecureLoopback:true);
        var options=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString) { SslMode=SslMode.Disable,Pooling=false };
        await using var proxy=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port);
        options.Host="127.0.0.1"; options.Port=proxy.Port;
        await using var uncertain=new NpgsqlConnection(options.ConnectionString); await uncertain.OpenAsync();
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid(); const string rawToken="abc.def.ghi";
        var input=new AuthorizationGateInput(check,Guid.NewGuid(),"demo.send.v1",new Uri("https://module.example/action"),new string('a',64),rawToken);
        var token=new VerifiedIntegrationActionToken("https://issuer.example","client","https://module.example",DateTimeOffset.UtcNow.AddMinutes(2),null,[],ImmutableArray.CreateRange(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))));
        var binding=new ResolvedIntegrationReceiver(1,receiver,tenant,installation,generation,[],DateTimeOffset.UtcNow.AddMinutes(1));
        var evidence=await store.ReserveAuthorizationCheckWithTimeAsync(receiver,check,default); Assert.NotNull(evidence);
        await using var tx=await uncertain.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        Assert.NotNull(await IntegrationAuthorizationReservation.ReserveAsync(uncertain,tx,binding,input,token,evidence,Guid.NewGuid(),default));
        proxy.DropNextCommitAcknowledgement();
        await Assert.ThrowsAnyAsync<Exception>(() => tx.CommitAsync()); Assert.True(proxy.DroppedCommit);
        Assert.Null(await store.ReserveAuthorizationCheckWithTimeAsync(receiver,check,default));
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.integration_authorization_checks WHERE receiver_id=$1 AND check_id=$2",receiver,check));
    }

    [Fact]
    public async Task Certificate_expiry_fences_the_reservation_and_decision_window()
    {
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid(); var tokenExpiry=DateTime.UtcNow.AddHours(1);
        Task<object?> Check(Guid id,DateTime certExpiry) => Exec(owner,"SELECT decision_expires_at FROM platform.reserve_integration_authorization_check_v3($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13)",tenant,installation,generation,receiver,id,Guid.NewGuid(),"demo.send.v1",new byte[32],new byte[32],DateTime.UnixEpoch,tokenExpiry,certExpiry,Guid.NewGuid());
        Assert.Null(await Check(check,DateTime.UtcNow.AddSeconds(-1)));
        var certEnd=DateTime.UtcNow.AddSeconds(3);
        var deadline=Assert.IsType<DateTime>(await Check(check,certEnd));
        Assert.True(deadline<=certEnd);
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        Assert.Equal(true,await Exec(owner,"SELECT decision_expires_at<=$1 FROM platform.integration_authorization_checks WHERE check_id=$2",certEnd,check));
    }

    [Fact]
    public async Task Replay_is_unique_per_receiver_across_tenants_and_retained_past_token_expiry()
    {
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid(); var expiry=DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds()).UtcDateTime;
        var retain=Assert.IsType<DateTime>(await Reserve(owner,tenant,receiver,check,expiry));
        Assert.True(retain>=expiry.AddHours(24));
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        Assert.Equal("demo.send.v1",await Exec(owner,"SELECT action_id FROM platform.integration_authorization_checks WHERE tenant_id=$1 AND check_id=$2",tenant,check));
        Assert.Null(await Reserve(owner,tenant,receiver,check,expiry));
        Assert.Null(await Reserve(owner,other,receiver,check,expiry));
        Assert.NotNull(await Reserve(owner,other,Guid.NewGuid(),check,expiry));
        Assert.Null(await Reserve(owner,tenant,receiver,Guid.NewGuid(),DateTime.UtcNow.AddSeconds(-1)));
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        var denied=await Assert.ThrowsAsync<PostgresException>(() => Reserve(app,tenant,receiver,Guid.NewGuid(),expiry));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
    }

    [Fact]
    public async Task Database_clock_rejects_token_not_yet_valid()
    {
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid(); var expiry=DateTime.UtcNow.AddHours(1);
        Assert.Null(await Reserve(owner,tenant,receiver,check,expiry,DateTime.UtcNow.AddMinutes(1)));
        Assert.NotNull(await Reserve(owner,tenant,receiver,check,expiry,DateTime.UtcNow.AddMinutes(-1)));
    }

    [Fact]
    public async Task Decision_window_never_outlives_the_verified_token()
    {
        var check=Guid.NewGuid();
        Assert.NotNull(await Reserve(owner,tenant,Guid.NewGuid(),check,DateTime.UtcNow.AddSeconds(4)));
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        Assert.Equal(true,await Exec(owner,"SELECT decision_expires_at<=token_expires_at FROM platform.integration_authorization_checks WHERE check_id=$1",check));
    }

    [Fact]
    public async Task Replay_readiness_rejects_public_execution_and_rls_drift()
    {
        await Exec(owner,"ALTER TABLE platform.integration_authorization_checks NO FORCE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await Exec(owner,"ALTER TABLE platform.integration_authorization_checks FORCE ROW LEVEL SECURITY");
        const string signature="platform.reserve_integration_authorization_check(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,uuid)";
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION {signature} TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await Exec(owner,$"REVOKE EXECUTE ON FUNCTION {signature} FROM PUBLIC");
        const string safeSignature="platform.reserve_integration_authorization_check_v2(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,timestamptz,uuid)";
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION {safeSignature} TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await Exec(owner,$"REVOKE EXECUTE ON FUNCTION {safeSignature} FROM PUBLIC");
        const string certificateSignature="platform.reserve_integration_authorization_check_v3(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,timestamptz,timestamptz,uuid)";
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION {certificateSignature} TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await Exec(owner,$"REVOKE EXECUTE ON FUNCTION {certificateSignature} FROM PUBLIC");
        const string actionSignature="platform.get_installation_action_approval(uuid,uuid,text,text,uuid)";
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION {actionSignature} TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }

    [Fact]
    public async Task Concurrent_duplicate_has_one_winner_and_unknown_commit_is_recoverable()
    {
        var receiver=Guid.NewGuid(); var check=Guid.NewGuid(); var expiry=DateTime.UtcNow.AddHours(1);
        await using var first=new NpgsqlConnection(db.MigrationConnectionString); await first.OpenAsync();
        await using var second=new NpgsqlConnection(db.MigrationConnectionString); await second.OpenAsync();
        await using var firstTx=await first.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        Assert.NotNull(await Reserve(first,tenant,receiver,check,expiry));
        var competitor=Reserve(second,other,receiver,check,expiry);
        Assert.NotSame(competitor,await Task.WhenAny(competitor,Task.Delay(250)));
        await firstTx.CommitAsync(); Assert.Null(await competitor.WaitAsync(TimeSpan.FromSeconds(5)));
        var options=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString) { SslMode=SslMode.Disable,Pooling=false };
        await using var proxy=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port);
        options.Host="127.0.0.1"; options.Port=proxy.Port;
        await using var uncertain=new NpgsqlConnection(options.ConnectionString); await uncertain.OpenAsync();
        var unknownCheck=Guid.NewGuid();
        await using var uncertainTx=await uncertain.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        Assert.NotNull(await Reserve(uncertain,tenant,receiver,unknownCheck,expiry));
        proxy.DropNextCommitAcknowledgement();
        await Assert.ThrowsAnyAsync<Exception>(() => uncertainTx.CommitAsync()); Assert.True(proxy.DroppedCommit);
        Assert.Null(await Reserve(owner,tenant,receiver,unknownCheck,expiry));
    }

    [Fact]
    public async Task Backward_database_clock_fails_closed_without_reserving()
    {
        await Exec(owner,"UPDATE platform.integration_authorization_clock SET last_seen=clock_timestamp()+interval '1 hour' WHERE singleton");
        var check=Guid.NewGuid();
        Assert.Null(await Reserve(owner,tenant,Guid.NewGuid(),check,DateTime.UtcNow.AddHours(2)));
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.integration_authorization_checks WHERE check_id=$1",check));
    }
}
