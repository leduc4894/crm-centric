using System.Net.Http.Json;
using Integration.Fixtures;
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using System.Data;
using Npgsql;
using Platform.Infrastructure.Integration;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using NSec.Cryptography;
using System.Buffers.Text;
using System.Text.Json.Nodes;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PublicKey = NSec.Cryptography.PublicKey;
using Platform.Infrastructure.Persistence;
using Platform.Api.Integration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Integration;

public sealed class InstallationWorkerLeaseTests : IAsyncLifetime
{
    private sealed class WorkerLog : ILogger
    {
        internal readonly ConcurrentQueue<string> Messages = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { Assert.Null(exception); Messages.Enqueue(formatter(state, exception)); }
    }
    private readonly PostgresFixture db = new(durableCommits: true);
    private readonly Guid tenant = Guid.NewGuid(), other = Guid.NewGuid(), work = Guid.NewGuid();
    private readonly string workerRole = "worker_" + Guid.NewGuid().ToString("N");
    private readonly string workerPassword = Guid.NewGuid().ToString("N");
    private NpgsqlConnection owner = null!, admin = null!;
    private PlatformDbContext context = null!;
    public async Task InitializeAsync()
    {
        await db.InitializeAsync();
        owner = new(db.MigrationConnectionString); await owner.OpenAsync();
        admin = new(db.AdminConnectionString); await admin.OpenAsync();
        context = new(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner, p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        await context.Database.MigrateAsync();
        await Exec(admin, $"CREATE ROLE {PostgresFixture.Quote(workerRole)} LOGIN PASSWORD '{workerPassword}' NOSUPERUSER NOBYPASSRLS");
        await Exec(admin, $"GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','correlation')", tenant);
        await Exec(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        var installation = Guid.NewGuid();
        await Exec(owner, "INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)", tenant, installation, Guid.NewGuid(), Guid.NewGuid());
        await Exec(owner, "INSERT INTO platform.installation_work(tenant_id,id,installation_id) VALUES($1,$2,$3)", tenant, work, installation);
        await Exec(owner, $"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(workerRole)}");
    }
    public async Task DisposeAsync() { await context.DisposeAsync(); await owner.DisposeAsync(); await admin.DisposeAsync(); await db.DisposeAsync(); }
    private static async Task<object?> Exec(NpgsqlConnection connection, string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return await command.ExecuteScalarAsync();
    }
    private enum HealthInterruption { RevokeBeforeSpend, LoseAcknowledgement, ExpireAfterSpend }

    [Fact]
    public async Task Truncate_without_activation_hold_preserves_callers_tenant_context()
    {
        await Exec(owner,"SELECT platform.create_tenant_with_owner($1,'Another','issuer','subject','fixture')",other);
        await using var login=await CreateAuthorityLoginAsync("truncate_"+Guid.NewGuid().ToString("N"));
        var role=PostgresFixture.Quote(login.UserName!);
        await Exec(admin,$"GRANT USAGE ON SCHEMA platform TO {role}; GRANT TRUNCATE ON ALL TABLES IN SCHEMA platform TO {role}");
        await Exec(login,"SELECT set_config('crm.tenant_id',$1,false)",other.ToString());
        await using (var transaction=await login.BeginTransactionAsync())
        {
            await Exec(login,"TRUNCATE platform.installations CASCADE");
            Assert.Equal(other.ToString(),await Exec(login,"SELECT current_setting('crm.tenant_id',true)"));
            await transaction.RollbackAsync();
        }
        await using (var transaction=await login.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
        {
            var denied=await Assert.ThrowsAsync<PostgresException>(()=>Exec(login,"TRUNCATE platform.installations CASCADE"));
            Assert.Equal("INSTALL_ACTIVATION_BARRIERS_PENDING",denied.MessageText);
            await transaction.RollbackAsync();
        }
    }

    [Fact]
    public async Task Activation_hold_survives_other_tenant_and_refuses_downgrade()
    {
        var installation=Assert.IsType<Guid>(await Exec(owner,"SELECT installation_id FROM platform.installation_work WHERE id=$1",work));
        var hold=Guid.NewGuid();
        await Exec(owner,"UPDATE platform.installations SET activation_hold=$3 WHERE tenant_id=$1 AND id=$2",tenant,installation,hold);
        await Exec(owner,"SELECT platform.create_tenant_with_owner($1,'Another','issuer','subject','fixture')",other);
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",other.ToString());
        Assert.Equal(true,await Exec(owner,"""
            INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id)
            VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,sha256(''::bytea),$4)
            RETURNING activation_hold IS NULL
            """,other,installation,Guid.NewGuid(),Guid.NewGuid()));
        Assert.Equal(true,await Exec(owner,"DELETE FROM platform.installations WHERE tenant_id=$1 AND id=$2 RETURNING true",other,installation));
        Assert.Equal(true,await Exec(owner,"""
            SELECT EXISTS(SELECT FROM pg_trigger WHERE tgrelid='platform.installations'::regclass
                AND tgname='preserve_installations_on_truncate' AND tgenabled='A' AND tgtype=34)
            """));
        await using var truncateLogin=await CreateAuthorityLoginAsync("truncate_"+Guid.NewGuid().ToString("N"));
        var truncateRole=PostgresFixture.Quote(truncateLogin.UserName!);
        await Exec(admin,$"GRANT USAGE ON SCHEMA platform TO {truncateRole}; GRANT TRUNCATE ON ALL TABLES IN SCHEMA platform TO {truncateRole}");
        await Exec(truncateLogin,"SELECT set_config('crm.tenant_id',$1,false)",other.ToString());
        var truncation=await Assert.ThrowsAsync<PostgresException>(()=>Exec(truncateLogin,"TRUNCATE platform.installations CASCADE"));
        Assert.Equal("INSTALL_ACTIVATION_BARRIERS_PENDING",truncation.MessageText);
        var downgrade=await Assert.ThrowsAsync<PostgresException>(()=>context.GetService<IMigrator>().MigrateAsync("20261201000900_CompleteIssuerObservation"));
        Assert.Contains("activation hold downgrade unsafe",downgrade.MessageText);
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        Assert.Equal(hold,await Exec(owner,"SELECT activation_hold FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
    }

    [Fact]
    public async Task Response_revocation_upgrade_requires_fresh_enrollment_for_existing_grants()
    {
        var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201000300_DelegatedResponseInspection");
        var old=Guid.NewGuid();
        await Exec(owner,"""
            INSERT INTO platform.activation_challenge_delegations
              (id,tenant_id,installation_id,work_id,lease,generation,actor_issuer,actor_subject,login_oid,login_name,peer,
               capability_hash,evidence_hash,expires_at,verify_response)
            SELECT $1,w.tenant_id,w.installation_id,w.id,1,gen_random_uuid(),'issuer','subject',r.oid,r.rolname,
                   sha256('peer'::bytea),sha256('synthetic'::bytea),sha256('evidence'::bytea),clock_timestamp()+interval '1 minute',true
            FROM platform.installation_work w,pg_roles r WHERE w.tenant_id=$2 AND w.id=$3 AND r.rolname=current_user
            """,old,tenant,work);
        Assert.Equal(true,await Exec(owner,"SELECT verify_response FROM platform.activation_challenge_delegations WHERE id=$1",old));
        await migrator.MigrateAsync("20261201000400_PermanentDelegatedResponseRevocation");
        Assert.Equal(false,await Exec(owner,"SELECT verify_response FROM platform.activation_challenge_delegations WHERE id=$1",old));
        var denied=await Assert.ThrowsAsync<PostgresException>(()=>Exec(owner,"UPDATE platform.activation_challenge_delegations SET verify_response=true WHERE id=$1",old));
        Assert.Equal("activation_response_regrant",denied.ConstraintName);
    }

    [Fact]
    public async Task Authority_functions_put_temporary_schema_last_and_qualify_catalog_roles()
    {
        foreach (var signature in new[] { "platform.claim_bound_issuer_preparation(uuid)", "platform.resolve_issuer_authority_lease(uuid,uuid,uuid,bigint,bytea)" })
        {
            Assert.Equal(true,await Exec(owner,"SELECT 'search_path=pg_catalog, pg_temp'=ANY(proconfig) AND position('pg_catalog.pg_roles' in prosrc)>0 FROM pg_proc WHERE oid=to_regprocedure($1)",signature));
        }
    }

    [Fact]
    public async Task Empty_authority_claim_transaction_allows_enrollment_and_trust_revocation()
    {
        await DatabaseRoleGrants.ApplyIssuerAuthorityClaimantAsync(owner,workerRole,db.ApplicationRole,default);
        await Exec(owner,"INSERT INTO platform.issuer_authority_enrollments(tenant_id,login_oid,login_name,cert_sha256) SELECT $1,oid,rolname,$3 FROM pg_roles WHERE rolname=$2",tenant,workerRole,RandomNumberGenerator.GetBytes(32));
        await Exec(owner,"UPDATE platform.installation_trust_head SET revision=1,snapshot=convert_to('{}','UTF8') WHERE singleton");
        await using var claimant=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString);
        await claimant.OpenAsync();
        await using var idleClaim = await claimant.BeginTransactionAsync();
        Assert.Null(await Exec(claimant,"SELECT work_id FROM platform.claim_bound_issuer_preparation($1)",tenant));
        await using var change = await owner.BeginTransactionAsync();
        await Exec(owner,"SET LOCAL lock_timeout='1500ms'");
        Assert.Equal(true,await Exec(owner,"UPDATE platform.issuer_authority_enrollments SET revoked_at=clock_timestamp() WHERE tenant_id=$1 RETURNING revoked_at IS NOT NULL",tenant));
        Assert.Equal(2L,await Exec(owner,"UPDATE platform.installation_trust_head SET revision=revision+1 WHERE singleton RETURNING revision"));
        await change.CommitAsync();
        await idleClaim.RollbackAsync();
    }

    [Fact]
    public async Task Authority_downgrade_refuses_stale_snapshot_and_enrollment_history()
    {
        var migration = new Platform.Infrastructure.Persistence.Migrations.IssuerAuthorityLeaseOwnership();
        var downgrade = Assert.Single(migration.DownOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>()).Sql;
        await using var rollback = new NpgsqlConnection(db.MigrationConnectionString);
        await rollback.OpenAsync();
        await using (var stale = await rollback.BeginTransactionAsync(IsolationLevel.RepeatableRead))
        {
            await Exec(rollback,"SELECT pg_current_snapshot()::text");
            await Exec(owner,"INSERT INTO platform.issuer_authority_enrollments(tenant_id,login_oid,login_name,cert_sha256) SELECT $1,oid,rolname,$3 FROM pg_roles WHERE rolname=$2",tenant,workerRole,RandomNumberGenerator.GetBytes(32));
            var error = await Assert.ThrowsAsync<PostgresException>(() => Exec(rollback,downgrade));
            Assert.Equal("25001",error.SqlState);
            await stale.RollbackAsync();
        }
        await using var current = await rollback.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var populated = await Assert.ThrowsAsync<PostgresException>(() => Exec(rollback,downgrade));
        Assert.Contains("issuer enrollments exist",populated.MessageText);
        await current.RollbackAsync();
    }

    private sealed class VaultWriteHold
    {
        internal readonly TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;
        internal int Calls => Volatile.Read(ref calls);
        internal async Task BeforeCreateAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
        }
    }

    private sealed record ReceiverFixture(WebApplication ManifestServer,Uri Origin,IPAddress Address,X509Certificate2 Certificate,
        string Repository,string ManifestHash,string SignedHealthPath);

    private async Task CheckBoundModulePreparationAsync(Guid installation,long activationToken,VaultKv2SecretStore vault,VaultFixture vaultServer,bool noActions,string? cancelDuring,ReceiverFixture fixture)
    {
        var credential = await InstallationCredentialProvisioner.ProvisionAsync(owner,tenant,installation,work,activationToken,
            "issuer","subject",Guid.NewGuid(),vault,default);
        Assert.Equal(CredentialProvisionResult.Stored,credential.Result);
        await using var issuer = new KeycloakGateFixture();
        await issuer.StartAsync("https://receiver.example",default);
        var module = await issuer.CreateModuleAuthorityAsync("modules","demo.actions.invoke",default,additionalScope:noActions || cancelDuring is not null ? null : "demo.panel.read");
        using var keycloak = KeycloakClientProvision.CreateLoopbackFixture(issuer.Endpoint, new KeycloakModuleIdentityScope("modules","fixture",module.ScopeId));
        await using var tls = await IssuerAuthorityTlsFixture.StartAsync();
        tls.PrimeCurrentCrl();
        var peerRole = "issuer_peer_"+Guid.NewGuid().ToString("N");
        var authorityRole = "issuer_execute_"+Guid.NewGuid().ToString("N");
        await using var claimant = await CreateAuthorityLoginAsync(peerRole);
        await using var authority = await CreateAuthorityLoginAsync(authorityRole);
        await DatabaseRoleGrants.ApplyIssuerAuthorityClaimantAsync(owner,peerRole,db.ApplicationRole,default);
        await DatabaseRoleGrants.ApplyIssuerAuthorityExecutorAsync(owner,authorityRole,db.ApplicationRole,default);
        await Exec(owner,"INSERT INTO platform.issuer_authority_enrollments(tenant_id,login_oid,login_name,cert_sha256) SELECT $1,oid,rolname,$3 FROM pg_roles WHERE rolname=$2",tenant,peerRole,tls.Client.GetCertHash(HashAlgorithmName.SHA256));
        await Exec(owner,"UPDATE platform.installation_work SET state='pending',lease_until=NULL,next_attempt_at=clock_timestamp() WHERE tenant_id=$1 AND id=$2",tenant,work);
        var token = Assert.IsType<long>(await Exec(claimant,"SELECT claim_token FROM platform.claim_bound_issuer_preparation($1)",tenant));
        var request = IssuerAuthorityRequest.Parse(JsonSerializer.SerializeToUtf8Bytes(new { tenantId=tenant, installationId=installation,
            workId=work, leaseToken=token, operation="prepare", correlationId=Guid.NewGuid() }));
        Task<IssuerProvisionOutcome> Prepare(X509Certificate2 caller, KeycloakClientProvision? adapter=null, NpgsqlConnection? connection=null,
            VaultKv2SecretStore? store=null,Func<Task>? beforeStart=null) => tls.ExchangeAsync(caller,tls.ServerFingerprint,async (stream,ct) =>
        {
            if (beforeStart is not null) await beforeStart().WaitAsync(ct);
            return await IssuerAuthorityPreparation.PrepareAsync(connection ?? authority,authorityRole,db.ApplicationRole,request,stream,[tls.Root],
                "https://issuer.example","modules","module-gate",store ?? vault,adapter ?? keycloak,module.Token,ct);
        });
        var denied = await Prepare(tls.Other);
        Assert.Equal(IssuerProvisionResult.GuardRejected,denied.Result);
        Assert.Equal(request.Correlation,denied.CorrelationId);
        using (var cancelled=new CancellationTokenSource())
        {
            cancelled.Cancel();
            var stopped=await tls.ExchangeAsync(tls.Client,tls.ServerFingerprint,(stream,_) =>
                IssuerAuthorityPreparation.PrepareAsync(authority,authorityRole,db.ApplicationRole,request,stream,[tls.Root],
                    "https://issuer.example","modules","module-gate",vault,keycloak,module.Token,cancelled.Token));
            Assert.Equal(IssuerProvisionResult.RemediationRequired,stopped.Result);
            Assert.Equal("INSTALL_ISSUER_AUTHORITY_UNAVAILABLE",stopped.Reason);
            Assert.Equal(request.Correlation,stopped.CorrelationId);
        }
        async Task<bool> Confirm(Guid[] operations) => Assert.IsType<bool>(await Exec(authority,
            "SELECT platform.confirm_bound_issuer_preparation($1,$2,$3,$4,$5,$6,$7)",tenant,installation,work,token,
            tls.Client.GetCertHash(HashAlgorithmName.SHA256),operations,Guid.NewGuid()));
        if (noActions)
        {
            var options=new NpgsqlConnectionStringBuilder(authority.ConnectionString) { SslMode=SslMode.Disable,Pooling=false };
            await using (var proxy=await PostgresCommitDropProxy.StartAsync(options.Host!,options.Port))
            {
                options.Host="127.0.0.1";
                options.Port=proxy.Port;
                options.PersistSecurityInfo=false;
                await using var interruptedConnection=await authority.CloneWithAsync(options.ConnectionString);
                await interruptedConnection.OpenAsync();
                // For an empty approved plan the second COMMIT records the receipt.
                proxy.DropCommitAcknowledgement(2);
                var uncertain=await Prepare(tls.Client,connection:interruptedConnection);
                Assert.Equal(IssuerProvisionResult.RemediationRequired,uncertain.Result);
                Assert.Equal("INSTALL_ISSUER_PREPARATION_UNKNOWN",uncertain.Reason);
                Assert.Equal(request.Correlation,uncertain.CorrelationId);
                Assert.True(proxy.DroppedCommit);
            }
            Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.issuer_authority_prepared_receipts WHERE tenant_id=$1 AND work_id=$2",tenant,work));
            var empty=await Prepare(tls.Client);
            Assert.Equal(IssuerProvisionResult.NotRequired,empty.Result);
            Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND work_id=$2",tenant,work));
            Assert.True(await Confirm([]));
            Assert.Equal(0,await Exec(owner,"SELECT cardinality(operation_ids) FROM platform.issuer_authority_prepared_receipts WHERE tenant_id=$1 AND work_id=$2",tenant,work));
            return;
        }
        Assert.False(await Confirm([]));
        var cancellingRevision=Assert.IsType<long>(await Exec(owner,"SELECT revision FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        var cancellationCorrelation=Guid.NewGuid();
        async Task<object?> Cancel(NpgsqlConnection? session=null) => await Exec(session ?? owner,"SELECT platform.request_installation_uninstall($1,$2,'issuer','subject',$3,$4)",tenant,installation,cancellingRevision,cancellationCorrelation);
        async Task CheckCancellation()
        {
            Assert.Equal("forbidden",await Exec(owner,"SELECT platform.request_installation_uninstall($1,$2,'issuer','unknown',$3,$4)",tenant,installation,cancellingRevision,Guid.NewGuid()));
            Assert.Equal("unavailable",await Exec(owner,"SELECT platform.request_installation_uninstall($1,$2,'issuer','subject',$3,$4)",other,installation,cancellingRevision,Guid.NewGuid()));
            Assert.Equal("stale",await Exec(owner,"SELECT platform.request_installation_uninstall($1,$2,'issuer','subject',$3,$4)",tenant,installation,cancellingRevision-1,Guid.NewGuid()));
            await using var duplicateSession=new NpgsqlConnection(db.MigrationConnectionString);
            await duplicateSession.OpenAsync();
            await Exec(duplicateSession,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
            Assert.All(await Task.WhenAll(Cancel(),Cancel(duplicateSession)),value=>Assert.Equal("pending",value));
            Assert.Equal("pending",await Cancel());
            Assert.Equal("disabled",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
            Assert.True(Assert.IsType<bool>(await Exec(owner,"SELECT platform.installation_disable_pending($1,$2)",tenant,installation)));
            Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.uninstall_requested' AND correlation_id=$3",tenant,installation,cancellationCorrelation.ToString()));
            Assert.Equal(true,await Exec(owner,"SELECT active_generation_id IS NULL FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
            await using var rollback=new NpgsqlConnection(db.MigrationConnectionString);
            await rollback.OpenAsync();
            await using var transaction=await rollback.BeginTransactionAsync();
            var migrator=new Platform.Infrastructure.Persistence.Migrations.ActivatingCancellation();
            var down=migrator.DownOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>().First().Sql;
            var refused=await Assert.ThrowsAsync<PostgresException>(()=>Exec(rollback,down));
            Assert.Contains("preparation cancellation exists",refused.MessageText);
            await transaction.RollbackAsync();
        }
        var role="cancel_cleanup_"+Guid.NewGuid().ToString("N");
        await using var cleanupSession=cancelDuring is null ? null : await CreateAuthorityLoginAsync(role);
        if (cleanupSession is not null) await DatabaseRoleGrants.ApplyPreparationRetirementAsync(owner,role,db.ApplicationRole,default);
        if (cancelDuring is "generation-vault-pin" or "legacy-generation-vault-pin" or "legacy-missing-generation-vault-pin")
        {
            using var mountAdmin=new HttpClient { BaseAddress=vaultServer.Endpoint };
            mountAdmin.DefaultRequestHeaders.Add("X-Vault-Token",vaultServer.Token);
            using var mounted=await mountAdmin.PostAsJsonAsync("v1/sys/mounts/second",new { type="kv",options=new { version="2" } });
            Assert.Equal(HttpStatusCode.NoContent,mounted.StatusCode);
            var wrongWrites=0;
            using var wrong=new VaultKv2SecretStore(vaultServer.Endpoint,"second",vaultServer.Token,allowInsecureLoopback:true,
                beforeFixtureCreate:_=>{ Interlocked.Increment(ref wrongWrites); return Task.CompletedTask; });
            var audience=Assert.IsType<string>(await Exec(owner,"SELECT split_part(manifest_url,'/',1)||'//'||split_part(manifest_url,'/',3) FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
            async Task<IssuerProvisionOutcome> Write(NpgsqlConnection dbSession,VaultKv2SecretStore selected,Func<Task>? start=null)
                => await tls.ExchangeAsync(tls.Client,tls.ServerFingerprint,async (stream,ct)=>
                {
                    var peer=new IssuerAuthorityPeer(request,stream,[tls.Root]);
                    var intent=Assert.IsType<IssuerProvisionIntent>(await InstallationIssuerIntentStore.PrepareAsync(dbSession,tenant,installation,work,token,
                        "issuer","subject","https://issuer.example","modules","module-gate",request.Correlation,ct,audience,true,peer));
                    if (start is not null) await start().WaitAsync(ct);
                    return await InstallationIssuerProvisioner.ProvisionAsync(dbSession,tenant,installation,work,token,"issuer","subject",intent,selected,keycloak,
                        module.Token,ct,true,peer);
                });
            if (cancelDuring is "legacy-generation-vault-pin" or "legacy-missing-generation-vault-pin")
            {
                // Persist metadata from the prior migration, without contacting a second provider.
                var oldPin=await wrong.ReadProviderPinAsync(default);
                var operation=await tls.ExchangeAsync(tls.Client,tls.ServerFingerprint,async (stream,ct)=>
                {
                    var peer=new IssuerAuthorityPeer(request,stream,[tls.Root]);
                    var intent=Assert.IsType<IssuerProvisionIntent>(await InstallationIssuerIntentStore.PrepareAsync(authority,tenant,installation,work,token,
                        "issuer","subject","https://issuer.example","modules","module-gate",request.Correlation,ct,audience,true,peer));
                    Assert.True(await InstallationIssuerIntentStore.AdvanceAsync(authority,tenant,installation,work,token,"issuer","subject",intent,
                        "prepared","secret_writing",ct,true,peer,oldPin));
                    return intent.OperationId;
                });
                await context.Database.MigrateAsync();
                Assert.Equal(false,await Exec(owner,"SELECT platform.finish_issuer_preparation($1,$2,$3,$4,'issuer','subject',ARRAY[]::text[])",tenant,installation,work,token));
                await CheckCancellation();
                await Exec(owner,"INSERT INTO platform.preparation_retirement_enrollments(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2",tenant,role);
                foreach (var store in new[] { vault,wrong })
                {
                    var outcome=await InstallationPreparationRetirement.RunCoreAsync(cleanupSession!,role,db.ApplicationRole,tenant,installation,cancellingRevision,
                        store,(_,_)=>throw new InvalidOperationException("unexpected issuer call"),()=>true,default);
                    Assert.Equal("INSTALL_RETIREMENT_GENERATION_REMEDIATION",outcome.Reason);
                    Assert.Equal(cancellationCorrelation,outcome.CorrelationId);
                }
                Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.preparation_retirement_receipts WHERE tenant_id=$1",tenant));
                var preserved=await Exec(owner,"SELECT vault_provider_pin FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation);
                if (cancelDuring=="legacy-generation-vault-pin") Assert.Equal(oldPin,preserved);
                else Assert.Equal(DBNull.Value,preserved);
                Assert.Equal("pending",await Cancel());
                return;
            }
            var wrongMount=await Write(authority,wrong);
            Assert.Equal(IssuerProvisionResult.RemediationRequired,wrongMount.Result);
            Assert.Equal("INSTALL_ISSUER_VAULT_GENERATION_REMEDIATION",wrongMount.Reason);
            Assert.Equal(0,wrongWrites);
            Assert.Equal(request.Correlation,wrongMount.CorrelationId);
            Assert.Equal("prepared",await Exec(owner,"SELECT state FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
            await using (var lookup=new NpgsqlCommand("SELECT operation_id,generation_id FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND installation_id=$2",owner))
            {
                lookup.Parameters.AddWithValue(tenant); lookup.Parameters.AddWithValue(installation);
                await using var row=await lookup.ExecuteReaderAsync();
                Assert.True(await row.ReadAsync());
                using var absent=await mountAdmin.GetAsync($"v1/second/metadata/{row.GetGuid(0):N}/{row.GetGuid(1):N}/issuer-client");
                Assert.Equal(HttpStatusCode.NotFound,absent.StatusCode);
            }
            var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clients=0;
            Task Together()
            {
                if (Interlocked.Increment(ref clients)==2) ready.SetResult();
                return ready.Task;
            }
            await using var competitor=await authority.CloneWithAsync(authority.ConnectionString);
            await competitor.OpenAsync();
            var results=await Task.WhenAll(Write(authority,vault,Together),Write(competitor,wrong,Together));
            Assert.Equal(IssuerProvisionResult.Disabled,results[0].Result);
            Assert.NotEqual(IssuerProvisionResult.Disabled,results[1].Result);
            Assert.Equal(0,wrongWrites);
            Assert.Equal(await vault.ReadProviderPinAsync(default),await Exec(owner,"SELECT vault_provider_pin FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
            return;
        }
        if (cancelDuring=="cancel-fair-effects")
        {
            var origins=(string[])(await Exec(owner,"SELECT ARRAY(SELECT DISTINCT split_part(a->>'endpoint','/',1)||'//'||split_part(a->>'endpoint','/',3) FROM jsonb_array_elements(convert_from(manifest_bytes,'UTF8')::jsonb->'actions') a) FROM platform.installation_manifest_snapshots WHERE tenant_id=$1 AND installation_id=$2",tenant,installation))!;
            Assert.Equal(2,origins.Length);
            var pin=await vault.ReadProviderPinAsync(default);
            var bindings=await tls.ExchangeAsync(tls.Client,tls.ServerFingerprint,async (stream,ct)=>
            {
                var peer=new IssuerAuthorityPeer(request,stream,[tls.Root]);
                var result=new List<VaultSecretBinding>();
                foreach (var audience in origins)
                {
                    var intent=Assert.IsType<IssuerProvisionIntent>(await InstallationIssuerIntentStore.PrepareAsync(authority,tenant,installation,work,token,
                        "issuer","subject","https://issuer.example","modules","module-gate",request.Correlation,ct,audience,true,peer,pin));
                    if (result.Count==0)
                    {
                        var missing=await Assert.ThrowsAsync<PostgresException>(()=>InstallationIssuerIntentStore.AdvanceAsync(authority,tenant,installation,work,token,
                            "issuer","subject",intent,"prepared","secret_writing",ct,true,peer));
                        Assert.Equal(PostgresErrorCodes.CheckViolation,missing.SqlState);
                    }
                    Assert.True(await InstallationIssuerIntentStore.AdvanceAsync(authority,tenant,installation,work,token,"issuer","subject",intent,
                        "prepared","secret_writing",ct,true,peer,pin));
                    result.Add(new(intent.OperationId,intent.GenerationId,"issuer-client",intent.Fingerprint));
                }
                return result.OrderBy(x=>x.OperationId.ToString("D"),StringComparer.Ordinal).ToArray();
            });
            var absent=bindings[0];
            var present=bindings[1];
            var key=RandomNumberGenerator.GetBytes(32);
            try { Assert.Equal(VaultCreateResult.Created,await vault.CreateAsync(present,key,default)); }
            finally { CryptographicOperations.ZeroMemory(key); }
            await CheckCancellation();
            await Exec(owner,"INSERT INTO platform.preparation_retirement_enrollments(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2",tenant,role);
            using var store=new VaultKv2SecretStore(vaultServer.Endpoint,"fixture",await vaultServer.CreateRetirementWorkerAsync(),allowInsecureLoopback:true);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(12));
            while (!Equals(1L,await Exec(owner,"SELECT count(*) FROM platform.preparation_retirement_receipts WHERE tenant_id=$1 AND effect_operation=$2 AND observation='vault_retired_v1'",tenant,present.OperationId)))
            {
                var outcome=await InstallationPreparationRetirement.RunCoreAsync(cleanupSession!,role,db.ApplicationRole,tenant,installation,cancellingRevision,store,
                    (_,_)=>throw new InvalidOperationException("unexpected issuer call"),()=>true,deadline.Token);
                Assert.Equal(cancellationCorrelation,outcome.CorrelationId);
                Assert.Equal("INSTALL_RETIREMENT_PROVIDER_UNAVAILABLE",outcome.Reason);
                await Task.Delay(100,deadline.Token);
            }
            Assert.Equal(VaultRetirementObservation.Retired,await store.ObserveRetirementAsync(present,1,default));
            var rewrite=await Assert.ThrowsAsync<PostgresException>(()=>Exec(owner,"UPDATE platform.installation_issuer_provision_intents SET vault_provider_pin=repeat('0',64) WHERE tenant_id=$1 AND operation_id=$2",tenant,present.OperationId));
            Assert.Contains("provider identity is immutable",rewrite.MessageText);
            Assert.Equal(pin,await Exec(owner,"SELECT vault_provider_pin FROM platform.preparation_retirement_receipts WHERE tenant_id=$1 AND effect_operation=$2 AND observation='vault_retired_v1'",tenant,present.OperationId));
            Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.preparation_retirement_receipts WHERE tenant_id=$1 AND effect_operation=$2",tenant,absent.OperationId));
            Assert.Equal("pending",await Cancel());
            return;
        }
        async Task VerifyRetirement(VaultSecretBinding issuerBinding,bool beforeArrival=false)
        {
            var session=Assert.IsType<NpgsqlConnection>(cleanupSession);
            if (beforeArrival)
            {
                await Exec(session,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
                Assert.Equal(0L,await Exec(session,"SELECT count(*) FROM platform.next_preparation_retirement($1,$2,$3)",tenant,installation,cancellingRevision));
                await Exec(owner,"INSERT INTO platform.preparation_retirement_enrollments(tenant_id,login_oid,login_name) SELECT $1,oid,rolname FROM pg_roles WHERE rolname=$2",tenant,role);
            }
            Assert.Equal(0L,await Exec(session,"SELECT count(*) FROM platform.next_preparation_retirement($1,$2,$3)",other,installation,cancellingRevision));
            Assert.Equal(false,await Exec(session,"SELECT platform.record_preparation_retirement($1,$2,$3,$4,$5,$6,'challenge',$7,'vault_retired_v1')",tenant,installation,cancellingRevision,Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),issuerBinding.Fingerprint));
            using var disable=KeycloakClientDisable.CreateLoopbackFixture(issuer.Endpoint);
            using var retirement=new VaultKv2SecretStore(vaultServer.Endpoint,"fixture",await vaultServer.CreateRetirementWorkerAsync(),allowInsecureLoopback:true);
            var issuerCalls=0;
            async Task<string> Run(string adminToken,VaultKv2SecretStore? selectedVault=null,Func<bool>? fresh=null)
            {
                // The stored module origin is shared with the production binding assertions.
                // Only the fixture HTTP adapter is routed to the isolated loopback provider.
                var outcome=await InstallationPreparationRetirement.RunCoreAsync(session,role,db.ApplicationRole,tenant,installation,cancellingRevision,selectedVault ?? retirement,
                    (target,ct)=>
                    {
                        issuerCalls++;
                        Assert.Equal("https://issuer.example",target.AdminOrigin);
                        Assert.Equal("modules",target.Realm);
                        Assert.Equal(issuerBinding.OperationId,target.ClientUuid);
                        return disable.DisableAsync(adminToken,target.Realm,target.ClientUuid,target.ClientId,target.CorrelationId,ct);
                    },fresh ?? (()=>true),default);
                Assert.Equal(cancellationCorrelation,outcome.CorrelationId);
                return outcome.Reason;
            }
            if (beforeArrival)
            {
                await vaultServer.SetSealedAsync(true);
                try
                {
                    Assert.Equal("INSTALL_RETIREMENT_PROVIDER_UNAVAILABLE",await Run(module.Token));
                    Assert.Equal("pending",await Cancel());
                }
                finally { await vaultServer.SetSealedAsync(false); }
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!Equals(issuerBinding.OperationId,await Exec(session,"SELECT effect FROM platform.next_preparation_retirement($1,$2,$3)",tenant,installation,cancellingRevision)))
                {
                    var outstanding=await Run(module.Token);
                    Assert.True(outstanding=="INSTALL_RETIREMENT_PROVIDER_UNAVAILABLE" ||
                        cancelDuring=="cancel-client-create" && outstanding=="INSTALL_RETIREMENT_ISSUER_UNKNOWN",outstanding);
                    await Task.Delay(100,deadline.Token);
                }
                Assert.Equal(cancelDuring=="cancel-client-create" ? "INSTALL_RETIREMENT_ISSUER_UNKNOWN" : "INSTALL_RETIREMENT_PROVIDER_UNAVAILABLE",await Run(module.Token));
                Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.preparation_retirement_receipts WHERE tenant_id=$1 AND effect_operation=$2",tenant,issuerBinding.OperationId));
                Assert.Equal("pending",await Cancel());
                return;
            }
            if (cancelDuring=="cancel-vault-write")
            {
                bool BeforeDelete()
                {
                    using var check=new NpgsqlCommand("SELECT NOT EXISTS(SELECT FROM platform.preparation_retirement_receipts WHERE tenant_id=$1 AND effect_operation=$2 AND observation='vault_bound_v1')",owner);
                    check.Parameters.AddWithValue(tenant); check.Parameters.AddWithValue(issuerBinding.OperationId);
                    return check.ExecuteScalar() is true;
                }
                using (var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(8)))
                {
                    while (BeforeDelete())
                    {
                        await Run(module.Token,fresh:BeforeDelete);
                        await Task.Delay(75,deadline.Token);
                    }
                }
                await using var secondVault=new VaultFixture();
                await secondVault.StartAsync();
                using var wrong=new VaultKv2SecretStore(secondVault.Endpoint,"fixture",await secondVault.CreateRetirementWorkerAsync(),allowInsecureLoopback:true);
                Assert.Equal("INSTALL_RETIREMENT_VAULT_MISMATCH",await Run(module.Token,wrong));
                using var stillPresent=await vault.ReadExactAsync(issuerBinding,1,default);
                Assert.Equal(32,stillPresent.Bytes.Length);
                Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.preparation_retirement_receipts WHERE tenant_id=$1 AND effect_operation=$2 AND observation='vault_retired_v1'",tenant,issuerBinding.OperationId));
            }
            if (cancelDuring=="cancel-client-create")
            {
                await issuer.SetPausedAsync(true,default);
                try
                {
                    Assert.Equal("INSTALL_RETIREMENT_PROVIDER_UNAVAILABLE",await Run(module.Token));
                    Assert.Equal(1,issuerCalls);
                    Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.preparation_retirement_receipts WHERE tenant_id=$1 AND effect_operation=$2",tenant,issuerBinding.OperationId));
                    Assert.Equal("pending",await Cancel());
                }
                finally { await issuer.SetPausedAsync(false,default); }
                Assert.Equal("INSTALL_RETIREMENT_PROVIDER_UNAVAILABLE",await Run("invalid"));
                var before=Assert.IsType<long>(await Exec(owner,"SELECT count(*) FROM platform.preparation_retirement_receipts WHERE tenant_id=$1",tenant));
                var options=new NpgsqlConnectionStringBuilder(session.ConnectionString) { SslMode=SslMode.Disable,Pooling=false };
                await using (var proxy=await PostgresCommitDropProxy.StartAsync(options.Host!,options.Port))
                {
                    options.Host="127.0.0.1"; options.Port=proxy.Port; options.PersistSecurityInfo=false;
                    await using var interrupted=await session.CloneWithAsync(options.ConnectionString);
                    await interrupted.OpenAsync();
                    // The first commit selects an effect; the second commits its provider observation.
                    proxy.DropCommitAcknowledgement(2);
                    var uncertain=await InstallationPreparationRetirement.RunCoreAsync(interrupted,role,db.ApplicationRole,tenant,installation,cancellingRevision,retirement,
                        (target,ct)=>disable.DisableAsync(module.Token,target.Realm,target.ClientUuid,target.ClientId,target.CorrelationId,ct),()=>true,default);
                    Assert.True(proxy.DroppedCommit);
                    Assert.Equal("INSTALL_RETIREMENT_STORE_UNAVAILABLE",uncertain.Reason);
                    Assert.Equal(cancellationCorrelation,uncertain.CorrelationId);
                }
                Assert.Equal(before+1,await Exec(owner,"SELECT count(*) FROM platform.preparation_retirement_receipts WHERE tenant_id=$1",tenant));
                Assert.Equal("pending",await Cancel());
            }
            using (var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(12)))
            {
                while (await Run(module.Token)!="INSTALL_RETIREMENT_OBSERVED") await Task.Delay(100,deadline.Token);
            }
            Assert.Equal("INSTALL_RETIREMENT_OBSERVED",await Run(module.Token));
            Assert.Equal(cancelDuring=="cancel-client-create" ? 5L : 4L,await Exec(owner,"SELECT count(*) FROM platform.preparation_retirement_receipts WHERE tenant_id=$1",tenant));
            Assert.Equal(false,await Exec(session,"SELECT has_table_privilege(current_user,'platform.preparation_retirement_receipts','SELECT,INSERT,UPDATE,DELETE')"));
            Assert.Equal(false,await Exec(session,"SELECT has_function_privilege(current_user,'platform.finish_installation_disable(uuid,uuid,bigint)','EXECUTE')"));
            await Exec(owner,"UPDATE platform.preparation_retirement_enrollments SET revoked_at=clock_timestamp() WHERE tenant_id=$1 AND login_name=$2",tenant,role);
            Assert.Equal(0L,await Exec(session,"SELECT count(*) FROM platform.next_preparation_retirement($1,$2,$3)",tenant,installation,cancellingRevision));
            await using (var rollback=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await rollback.OpenAsync();
                await using var tx=await rollback.BeginTransactionAsync();
                var migration=new Platform.Infrastructure.Persistence.Migrations.PreparationRetirementReceipts();
                var sql=Assert.Single(migration.DownOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>()).Sql;
                var refused=await Assert.ThrowsAsync<PostgresException>(()=>Exec(rollback,sql));
                Assert.Contains("retirement observations exist",refused.MessageText);
                await tx.RollbackAsync();
            }
            VaultSecretBinding challenge;
            await using (var lookup=new NpgsqlCommand("SELECT operation_id,generation_id,binding_fingerprint FROM platform.installation_credential_intents WHERE tenant_id=$1 AND installation_id=$2",owner))
            {
                lookup.Parameters.AddWithValue(tenant);
                lookup.Parameters.AddWithValue(installation);
                await using var result=await lookup.ExecuteReaderAsync();
                Assert.True(await result.ReadAsync());
                challenge=new(result.GetGuid(0),result.GetGuid(1),"challenge",result.GetString(2));
                Assert.False(await result.ReadAsync());
            }
            foreach (var binding in new[] { issuerBinding,challenge })
            {
                Assert.True(await retirement.RetirementPolicyIsSafeAsync(binding,default));
                Assert.Equal(VaultRetirementObservation.Retired,await retirement.ObserveRetirementAsync(binding,1,default));
                await Assert.ThrowsAsync<VaultSecretException>(()=>vault.ReadExactAsync(binding,1,default));
                Assert.Equal(VaultCreateResult.Rejected,await vault.CreateAsync(binding,new byte[32],default));
            }
            Assert.Equal("pending",await Cancel());
        }
        async Task Revoke()
        {
            Assert.True(await Exec(owner,"UPDATE platform.issuer_authority_enrollments SET revoked_at=clock_timestamp() WHERE tenant_id=$1 AND revoked_at IS NULL RETURNING revoked_at IS NOT NULL",tenant) is true);
        }
        async Task Reenroll()
        {
            await Exec(owner,"INSERT INTO platform.issuer_authority_enrollments(tenant_id,login_oid,login_name,cert_sha256) SELECT $1,oid,rolname,$3 FROM pg_roles WHERE rolname=$2",tenant,peerRole,tls.Client.GetCertHash(HashAlgorithmName.SHA256));
            await Exec(owner,"UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",tenant,work);
            var newToken=Assert.IsType<long>(await Exec(claimant,"SELECT claim_token FROM platform.claim_bound_issuer_preparation($1)",tenant));
            Assert.True(newToken>token);
            token=newToken;
            request=IssuerAuthorityRequest.Parse(JsonSerializer.SerializeToUtf8Bytes(new { tenantId=tenant, installationId=installation,
                workId=work, leaseToken=token, operation="prepare", correlationId=Guid.NewGuid() }));
        }
        async Task<VaultSecretBinding> ReadWritingIntent()
        {
            await using var command=new NpgsqlCommand("SELECT operation_id,generation_id,binding_fingerprint FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND work_id=$2 AND state='secret_writing'",owner);
            command.Parameters.AddWithValue(tenant); command.Parameters.AddWithValue(work);
            await using var rows=await command.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            var binding=new VaultSecretBinding(rows.GetGuid(0),rows.GetGuid(1),"issuer-client",rows.GetString(2));
            Assert.False(await rows.ReadAsync());
            return binding;
        }
        await using var concurrent=await authority.CloneWithAsync(authority.ConnectionString);
        await concurrent.OpenAsync();
        var bothReady=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entrants=0;
        Task StartTogether()
        {
            if (Interlocked.Increment(ref entrants)==2) bothReady.SetResult();
            return bothReady.Task;
        }
        var vaultHold=new VaultWriteHold();
        // Verify the fixture itself can hold two writers without manufacturing a failure.
        var control=new VaultWriteHold();
        var firstControl=control.BeforeCreateAsync(default);
        var secondControl=control.BeforeCreateAsync(default);
        control.Release.TrySetResult();
        await Task.WhenAll(firstControl,secondControl);
        Assert.Equal(2,control.Calls);
        using var delayedVault=new VaultKv2SecretStore(vaultServer.Endpoint,"fixture",vaultServer.Token,allowInsecureLoopback:true,
            beforeFixtureCreate:vaultHold.BeforeCreateAsync);
        var initial=new[] { Prepare(tls.Client,store:delayedVault,beforeStart:StartTogether),
            Prepare(tls.Client,connection:concurrent,store:delayedVault,beforeStart:StartTogether) };
        VaultSecretBinding lateBinding;
        try
        {
            await vaultHold.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var competing=await Task.WhenAny(initial).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(IssuerProvisionResult.RemediationRequired,(await competing).Result);
            lateBinding=await ReadWritingIntent();
            using var read=new HttpClient { BaseAddress=vaultServer.Endpoint };
            using var metadata=new HttpRequestMessage(HttpMethod.Get,$"v1/fixture/metadata/{lateBinding.OperationId:N}/{lateBinding.GenerationId:N}/issuer-client");
            metadata.Headers.Add("X-Vault-Token",vaultServer.Token);
            using var absent=await read.SendAsync(metadata,HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.NotFound,absent.StatusCode);
            if (cancelDuring=="cancel-vault-write") { await CheckCancellation(); await VerifyRetirement(lateBinding,beforeArrival:true); }
            else await Revoke();
        }
        finally { vaultHold.Release.TrySetResult(); }
        Assert.All(await Task.WhenAll(initial),result=>Assert.Equal(IssuerProvisionResult.RemediationRequired,result.Result));
        Assert.Equal(1,vaultHold.Calls);
        using (await vault.ReadExactAsync(lateBinding,1,default)) { }
        Assert.Equal(lateBinding,await ReadWritingIntent());
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.issuer_authority_prepared_receipts WHERE tenant_id=$1",tenant));
        Assert.Equal(IssuerProvisionResult.GuardRejected,(await Prepare(tls.Client)).Result);
        if (cancelDuring=="cancel-vault-write") { await VerifyRetirement(lateBinding); return; }
        await Reenroll();

        var sendHeld=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var created=false;
        using var lostResponse=KeycloakClientProvision.CreateLoopbackFixture(issuer.Endpoint,new KeycloakModuleIdentityScope("modules","fixture",module.ScopeId),
            afterFixtureCreate:ct=>{ created=true; throw new IOException(); },
            beforeFixtureCreate:async ct=>{ sendHeld.SetResult(); await release.Task.WaitAsync(ct); });
        var interrupted=Prepare(tls.Client,lostResponse);
        try
        {
            await sendHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (cancelDuring=="cancel-client-create") { await CheckCancellation(); await VerifyRetirement(lateBinding,beforeArrival:true); }
            else await Revoke();
        }
        finally { release.TrySetResult(); }
        Assert.Equal(IssuerProvisionResult.RemediationRequired,(await interrupted).Result);
        Assert.True(created);
        // Observe the actual target while the revoked caller is still fenced.
        var lateAudience=Assert.IsType<string>(await Exec(owner,"SELECT audience FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND operation_id=$2 AND state='client_creating'",tenant,lateBinding.OperationId));
        var lateClientId=KeycloakClientProvision.ClientIdFor(installation,lateBinding.GenerationId,lateAudience);
        using (var observed=new HttpClient { BaseAddress=issuer.Endpoint })
        {
            using var read=new HttpRequestMessage(HttpMethod.Get,$"admin/realms/modules/clients/{lateBinding.OperationId:D}");
            read.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",module.Token);
            using var response=await observed.SendAsync(read);
            Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            using var profile=JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            Assert.Equal(lateClientId,profile.RootElement.GetProperty("clientId").GetString());
            Assert.False(profile.RootElement.GetProperty("enabled").GetBoolean());
            using var secret=await vault.ReadExactAsync(lateBinding,1,default);
            using var refused=await observed.PostAsync("realms/modules/protocol/openid-connect/token",new FormUrlEncodedContent(
                new Dictionary<string,string> { ["grant_type"]="client_credentials",["client_id"]=lateClientId,["client_secret"]=Base64Url.EncodeToString(secret.Bytes.Span) }));
            Assert.Equal(HttpStatusCode.Unauthorized,refused.StatusCode);
        }
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.issuer_authority_prepared_receipts WHERE tenant_id=$1",tenant));
        Assert.Equal(IssuerProvisionResult.GuardRejected,(await Prepare(tls.Client)).Result);
        if (cancelDuring=="cancel-client-create") { await VerifyRetirement(lateBinding); return; }
        await Reenroll();
        var firstAudience=Assert.IsType<string>(await Exec(owner,"SELECT audience FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND work_id=$2",tenant,work));
        var completedOperation=await tls.ExchangeAsync(tls.Client,tls.ServerFingerprint,async (stream,ct)=>
        {
            var peer=new IssuerAuthorityPeer(request,stream,[tls.Root]);
            var intent=Assert.IsType<IssuerProvisionIntent>(await InstallationIssuerIntentStore.PrepareAsync(authority,tenant,installation,work,token,
                "issuer","subject","https://issuer.example","modules","module-gate",request.Correlation,ct,firstAudience,issuerWorker:true,authority:peer));
            var incomplete=await InstallationIssuerProvisioner.ProvisionAsync(authority,tenant,installation,work,token,
                "issuer","subject",intent,vault,keycloak,module.Token,ct,issuerWorker:true,authority:peer);
            Assert.Equal(IssuerProvisionResult.Disabled,incomplete.Result);
            return intent.OperationId;
        });
        Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND work_id=$2",tenant,work));
        Assert.False(await Confirm([completedOperation]));
        var prepared = await Prepare(tls.Client);
        Assert.Equal(IssuerProvisionResult.Disabled,prepared.Result);
        Assert.Equal(request.Correlation,prepared.CorrelationId);
        await using (var inspect = new NpgsqlCommand("SELECT operation_id,generation_id,binding_fingerprint,audience FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND work_id=$2 AND state='client_disabled'",owner))
        {
            inspect.Parameters.Add(new NpgsqlParameter { Value=tenant });
            inspect.Parameters.Add(new NpgsqlParameter { Value=work });
            await using var rows=await inspect.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            var binding=new VaultSecretBinding(rows.GetGuid(0),rows.GetGuid(1),"issuer-client",rows.GetString(2));
            var clientId=KeycloakClientProvision.ClientIdFor(installation,rows.GetGuid(1),rows.GetString(3));
            using var secret=await vault.ReadExactAsync(binding,1,default);
            using var oidc=new HttpClient { BaseAddress=issuer.Endpoint };
            using var refused=await oidc.PostAsync("realms/modules/protocol/openid-connect/token",new FormUrlEncodedContent(
                new Dictionary<string,string> { ["grant_type"]="client_credentials",["client_id"]=clientId,["client_secret"]=Base64Url.EncodeToString(secret.Bytes.Span) }));
            Assert.Equal(HttpStatusCode.Unauthorized,refused.StatusCode);
            var firstOperation=rows.GetGuid(0);
            Assert.True(await rows.ReadAsync());
            Assert.NotEqual(firstOperation,rows.GetGuid(0));
            Assert.False(await rows.ReadAsync());
            Assert.False(await Confirm([firstOperation]));
        }
        var replays=await Task.WhenAll(Prepare(tls.Client),Prepare(tls.Client,connection:concurrent));
        Assert.All(replays,result=>Assert.Equal(IssuerProvisionResult.Disabled,result.Result));
        Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.issuer_authority_prepared_receipts WHERE tenant_id=$1 AND work_id=$2 AND claim_token=$3",tenant,work,token));
        var generation=Assert.IsType<Guid>(await Exec(owner,"SELECT DISTINCT generation_id FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND work_id=$2",tenant,work));
        var audiences=Assert.IsType<string[]>(await Exec(owner,"SELECT array_agg(audience ORDER BY audience) FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND work_id=$2",tenant,work));
        var receiver=Guid.NewGuid();
        byte[] ReceiverSnapshot(IEnumerable<string> destinations,bool excessScope=false) => JsonSerializer.SerializeToUtf8Bytes(new {
            receivers=new[] { new { id=receiver,certificateSha256=new string('a',64),status="active" } },
            bindings=destinations.Select(audience=>new { issuer="https://issuer.example/realms/modules",clientId=KeycloakClientProvision.ClientIdFor(installation,generation,audience),
                audience,receiverId=receiver,tenantId=tenant,installationId=installation,generationId=generation,scopes=audience!="https://actions.example.net" ? new[] { "demo.actions.invoke" } : excessScope ? new[] { "demo.panel.read","demo.actions.invoke" } : new[] { "demo.panel.read" },status="active" })
        });
        async Task<int> Bind(Guid requestedTenant) => (await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,
            arguments:["--bind-prepared-issuer-clients",requestedTenant.ToString(),installation.ToString(),generation.ToString(),work.ToString(),token.ToString()])).ExitCode;
        Assert.Equal(1L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,ReceiverSnapshot(audiences.Where(a=>a!="https://actions.example.net")),0,Guid.NewGuid(),default));
        Assert.NotEqual(0,await Bind(tenant));
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_issuer_bindings WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.issuer_bound'",tenant,installation));
        const string secondary="https://actions.example.net";
        const string setScopes="UPDATE platform.installation_issuer_provision_intents SET scopes=$3 WHERE tenant_id=$1 AND installation_id=$2 AND audience=$4 RETURNING scopes";
        Assert.Equal(new[] { "demo.panel.read" },Assert.IsType<string[]>(await Exec(owner,"SELECT scopes FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND installation_id=$2 AND audience=$3",tenant,installation,secondary)));
        await Exec(owner,setScopes,tenant,installation,new[] { "demo.panel.read","demo.actions.invoke" },secondary);
        Assert.Equal(2L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,ReceiverSnapshot(audiences,excessScope:true),1,Guid.NewGuid(),default));
        Assert.NotEqual(0,await Bind(tenant));
        await Exec(owner,setScopes,tenant,installation,new[] { "demo.panel.read" },secondary);
        Assert.Equal(3L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,ReceiverSnapshot(audiences),2,Guid.NewGuid(),default));

        await using (var blocker=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await blocker.OpenAsync();
            await using var held=await blocker.BeginTransactionAsync();
            await Exec(blocker,"SELECT revision FROM platform.integration_receiver_trust_head WHERE singleton FOR UPDATE");
            await Exec(owner,"UPDATE platform.installation_approvals SET approved_at=clock_timestamp()-interval '24 hours'+interval '8 seconds' WHERE tenant_id=$1 AND installation_id=$2",tenant,installation);
            var pending=Bind(tenant);
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(6));
            while (await Exec(admin,"SELECT EXISTS(SELECT FROM pg_stat_activity WHERE $1=ANY(pg_blocking_pids(pid)))",blocker.ProcessID) is not true)
                await Task.Delay(25,deadline.Token);
            await Exec(owner,"SELECT pg_sleep(greatest(0,extract(epoch FROM approved_at+interval '24 hours'-clock_timestamp())+0.1)) FROM platform.installation_approvals WHERE tenant_id=$1 AND installation_id=$2",tenant,installation);
            await held.CommitAsync();
            Assert.NotEqual(0,await pending);
        }
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_issuer_bindings WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.issuer_bound'",tenant,installation));
        await Exec(owner,"UPDATE platform.installation_approvals SET approved_at=clock_timestamp() WHERE tenant_id=$1 AND installation_id=$2",tenant,installation);
        Assert.NotEqual(0,await Bind(other));
        Assert.Equal(0,await Bind(tenant));
        Assert.Equal(0,await Bind(tenant));
        Assert.Equal(2L,await Exec(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.issuer_bound'",tenant,installation));
        Assert.Equal(audiences.Single(a=>a!="https://actions.example.net"),await Exec(owner,"SELECT audience FROM platform.installation_issuer_bindings WHERE tenant_id=$1 AND installation_id=$2 AND primary_binding",tenant,installation));
        await CheckPrimaryIssuerObservation(issuer,tls,vault,installation,generation,token,vaultServer,fixture);
        var migration=new Platform.Infrastructure.Persistence.Migrations.BoundIssuerPreparation();
        var downgrade=Assert.Single(migration.DownOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>()).Sql;
        await using (var rollback=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await rollback.OpenAsync();
            await using var tx=await rollback.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            var refused=await Assert.ThrowsAsync<PostgresException>(()=>Exec(rollback,downgrade));
            Assert.Contains("issuer preparation receipts exist",refused.MessageText);
            await tx.RollbackAsync();
        }
        Assert.Equal("activating",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,(await Assert.ThrowsAsync<PostgresException>(() =>
            Exec(authority,"SELECT platform.advance_installation_issuer_provision_intent($1,$2,$3,$4,'issuer','subject',$5,'x','client_creating','client_disabled')",tenant,installation,work,token,Guid.NewGuid()))).SqlState);
        await CheckCancellation();
        Assert.Equal(IssuerProvisionResult.GuardRejected,(await Prepare(tls.Client)).Result);
    }

    private async Task CheckPrimaryIssuerObservation(KeycloakGateFixture issuer,IssuerAuthorityTlsFixture tls,VaultKv2SecretStore vault,
        Guid installation,Guid generation,long lease,VaultFixture vaultServer,ReceiverFixture fixture)
    {
        var role="issuer_observe_"+Guid.NewGuid().ToString("N");
        await using var reader=await CreateAuthorityLoginAsync(role);
        await DatabaseRoleGrants.ApplyIssuerObservationAsync(owner,role,db.ApplicationRole,default);
        await Exec(admin,$"ALTER ROLE {PostgresFixture.Quote(role)} SET log_parameter_max_length=0; ALTER ROLE {PostgresFixture.Quote(role)} SET log_parameter_max_length_on_error=0");
        await reader.CloseAsync(); await reader.OpenAsync();
        await Exec(owner,"SET TimeZone='UTC'; SET bytea_output='hex'");
        await Exec(reader,"SET TimeZone='Asia/Ho_Chi_Minh'; SET bytea_output='escape'");
        Assert.Equal("UTC:hex",await Exec(owner,"SELECT current_setting('TimeZone')||':'||current_setting('bytea_output')"));
        Assert.Equal("Asia/Ho_Chi_Minh:escape",await Exec(reader,"SELECT current_setting('TimeZone')||':'||current_setting('bytea_output')"));
        var peer=tls.Client.GetCertHash(HashAlgorithmName.SHA256);
        Assert.Null(await PrimaryIssuerObservationGrant.EnrollAsync(owner,other,installation,generation,work,lease,role,db.ApplicationRole,peer,default));
        using var grant=await PrimaryIssuerObservationGrant.EnrollAsync(owner,tenant,installation,generation,work,lease,role,db.ApplicationRole,peer,default);
        Assert.NotNull(grant);
        using var completeGrant=await PrimaryIssuerObservationGrant.EnrollAsync(owner,tenant,installation,generation,work,lease,role,db.ApplicationRole,peer,default,complete:true);
        Assert.NotNull(completeGrant);
        var denied=await Assert.ThrowsAsync<PostgresException>(()=>Exec(reader,"SELECT * FROM platform.primary_issuer_observation_grants"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
        var clients=new List<(string Client,Guid Operation,string Fingerprint)>();
        await using (var row=new NpgsqlCommand("""
            SELECT b.client_id,b.client_uuid,x.binding_fingerprint FROM platform.installation_issuer_bindings b
            JOIN platform.installation_issuer_provision_intents x ON (x.tenant_id,x.operation_id)=(b.tenant_id,b.client_uuid)
            WHERE b.tenant_id=$1 AND b.installation_id=$2 AND b.generation_id=$3 ORDER BY b.audience COLLATE "C"
            """,owner))
        {
            foreach (var value in new[]{tenant,installation,generation}) row.Parameters.Add(new NpgsqlParameter { Value=value });
            await using var values=await row.ExecuteReaderAsync();
            while (await values.ReadAsync()) clients.Add((values.GetString(0),values.GetGuid(1),values.GetString(2)));
        }
        Assert.Equal(2,clients.Count);
        using var providerAdmin=new HttpClient {BaseAddress=issuer.Endpoint};
        providerAdmin.DefaultRequestHeaders.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",issuer.AdminToken);
        const string gate="module-gate";
        var gateSecret=Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("N"));
        try
        {
            using var gateClient=await providerAdmin.PostAsJsonAsync("admin/realms/modules/clients",new {clientId=gate,secret=Encoding.ASCII.GetString(gateSecret),
                enabled=true,publicClient=false,serviceAccountsEnabled=false,standardFlowEnabled=false,directAccessGrantsEnabled=false,fullScopeAllowed=false});
            Assert.Equal(HttpStatusCode.Created,gateClient.StatusCode);
            using var oidc=new HttpClient {BaseAddress=issuer.Endpoint};
            async Task<string> Issue((string Client,Guid Operation,string Fingerprint) client)
            {
                using var enabled=await providerAdmin.PutAsJsonAsync("admin/realms/modules/clients/"+client.Operation.ToString("D"),new {enabled=true});
                Assert.Equal(HttpStatusCode.NoContent,enabled.StatusCode);
                using var stored=await vault.ReadExactAsync(new(client.Operation,generation,"issuer-client",client.Fingerprint),1,default);
                using var issued=await oidc.PostAsync("realms/modules/protocol/openid-connect/token",new FormUrlEncodedContent(new Dictionary<string,string>{
                    ["client_id"]=client.Client,["client_secret"]=Base64Url.EncodeToString(stored.Bytes.Span),["grant_type"]="client_credentials"}));
                Assert.Equal(HttpStatusCode.OK,issued.StatusCode);
                using var document=JsonDocument.Parse(await issued.Content.ReadAsByteArrayAsync());
                return document.RootElement.GetProperty("access_token").GetString()!;
            }
            var raw=await Issue(clients[0]); var secondaryToken=await Issue(clients[1]);
            var replies=0; var revoke=false; var mutateSecondary=false;
            await KeycloakObservationHttps.RunEnrolledAsync(issuer.Endpoint,"modules",async (bridge,networks,root)=>
            {
                using var provider=EnrolledIssuerObservation.ForFixture("https://issuer.example","modules",gate,gateSecret,networks,bridge,root);
                using var wrong=EnrolledIssuerObservation.ForFixture("https://issuer.example","fixture",gate,gateSecret,networks,bridge,root);
                using var wrongGate=EnrolledIssuerObservation.ForFixture("https://issuer.example","modules","other-gate",gateSecret,networks,bridge,root);
                Task<bool> Observe(EnrolledIssuerObservation authority,X509Certificate2 caller) => tls.ExchangeAsync(caller,tls.ServerFingerprint,async (stream,ct)=>
                {
                    await authority.ObserveAsync(grant,reader,stream,[tls.Root],raw,ct);
                    return true;
                });
                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Observe(provider,tls.Other));
                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Observe(wrong,tls.Client));
                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Observe(wrongGate,tls.Client));
                Assert.Equal(0,replies);
                Assert.True(await Observe(provider,tls.Client));
                Assert.Equal(1,replies);
                Assert.Equal("Asia/Ho_Chi_Minh:escape",await Exec(reader,"SELECT current_setting('TimeZone')||':'||current_setting('bytea_output')"));
                // Both timestamps remain inside the approval window. Only the pinned evidence changed.
                const string shiftApproval="UPDATE platform.installation_approvals SET approved_at=approved_at+$3 WHERE tenant_id=$1 AND installation_id=$2";
                await Exec(owner,shiftApproval,tenant,installation,TimeSpan.FromSeconds(-1));
                var changed=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>tls.ExchangeAsync(tls.Client,tls.ServerFingerprint,
                    (stream,ct)=>grant.ReadAsync(reader,stream,[tls.Root],ct)));
                Assert.Equal("INSTALL_ISSUER_OBSERVATION_DENIED",changed.Reason);
                await Exec(owner,shiftApproval,tenant,installation,TimeSpan.FromSeconds(1));
                Assert.Equal(1,replies);
                Task<bool> Complete(PrimaryIssuerObservationGrant selected,params string[] tokens)=>tls.ExchangeAsync(tls.Client,tls.ServerFingerprint,async (stream,ct)=>
                {
                    await provider.ObserveCompleteAsync(selected,reader,stream,[tls.Root],tokens,ct);
                    return true;
                });
                var baseline=replies;
                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Complete(grant,raw,secondaryToken));
                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Complete(completeGrant,raw));
                Assert.Equal(baseline,replies);
                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Complete(completeGrant,raw,raw));
                Assert.Equal(baseline+1,replies);
                Assert.True(await Complete(completeGrant,raw,secondaryToken));
                Assert.Equal(baseline+3,replies);
                await CheckCombinedPreflight(fixture,vaultServer,vault,tls,provider,reader,role,installation,generation,lease,[raw,secondaryToken],()=>replies);
                Assert.Equal(baseline+5,replies);
                mutateSecondary=true;
                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Complete(completeGrant,raw,secondaryToken));
                Assert.Equal(baseline+7,replies); // both issuer observations succeeded before CRM rejected the changed set
                await Exec(owner,"UPDATE platform.installation_issuer_provision_intents SET scopes=array_remove(scopes,'test.changed') WHERE tenant_id=$1 AND operation_id=$2",tenant,clients[1].Operation);
                using var secondarySecret=await vault.ReadExactAsync(new(clients[1].Operation,generation,"issuer-client",clients[1].Fingerprint),1,default);
                using var revocation=await oidc.PostAsync("realms/modules/protocol/openid-connect/revoke",new FormUrlEncodedContent(new Dictionary<string,string>{
                    ["client_id"]=clients[1].Client,["client_secret"]=Base64Url.EncodeToString(secondarySecret.Bytes.Span),["token"]=secondaryToken,["token_type_hint"]="access_token"}));
                Assert.Equal(HttpStatusCode.OK,revocation.StatusCode);
                using var inactive=await oidc.PostAsync("realms/modules/protocol/openid-connect/token/introspect",new FormUrlEncodedContent(new Dictionary<string,string>{
                    ["client_id"]=gate,["client_secret"]=Encoding.ASCII.GetString(gateSecret),["token"]=secondaryToken}));
                Assert.Equal(HttpStatusCode.OK,inactive.StatusCode);
                using var sampled=JsonDocument.Parse(await inactive.Content.ReadAsByteArrayAsync());
                Assert.False(sampled.RootElement.GetProperty("active").GetBoolean());
                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Complete(completeGrant,raw,secondaryToken));
                Assert.Equal(baseline+9,replies);
                var priorRevoke=replies;
                revoke=true;
                var refused=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Observe(provider,tls.Client));
                Assert.Equal("INSTALL_ISSUER_OBSERVATION_DENIED",refused.Reason);
                Assert.Equal(grant.Correlation,refused.CorrelationId);
                Assert.Equal(priorRevoke+1,replies);
                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Observe(provider,tls.Client));
                Assert.Equal(priorRevoke+1,replies);
            },async ()=>
            {
                replies++;
                if (mutateSecondary)
                {
                    mutateSecondary=false;
                    await Exec(owner,"UPDATE platform.installation_issuer_provision_intents SET scopes=array_append(scopes,'test.changed') WHERE tenant_id=$1 AND operation_id=$2",tenant,clients[1].Operation);
                }
                if (revoke) Assert.Equal(true,await Exec(owner,"UPDATE platform.issuer_authority_enrollments SET revoked_at=clock_timestamp() WHERE tenant_id=$1 AND cert_sha256=$2 AND revoked_at IS NULL RETURNING true",tenant,peer));
            });
        }
        finally { CryptographicOperations.ZeroMemory(gateSecret); }
    }

    private async Task CheckCombinedPreflight(ReceiverFixture fixture,VaultFixture vaultServer,VaultKv2SecretStore vault,
        IssuerAuthorityTlsFixture tls,EnrolledIssuerObservation issuer,NpgsqlConnection issuerReader,string issuerRole,
        Guid installation,Guid generation,long lease,string[] tokens,Func<int> introspectionCount)
    {
        var role="preflight_receiver_"+Guid.NewGuid().ToString("N");
        await using var executor=await CreateAuthorityLoginAsync(role);
        await DatabaseRoleGrants.ApplyChallengeAuthorityAsync(owner,role,db.ApplicationRole,default);
        await Exec(admin,$"ALTER ROLE {PostgresFixture.Quote(role)} SET log_parameter_max_length=0; ALTER ROLE {PostgresFixture.Quote(role)} SET log_parameter_max_length_on_error=0");
        await executor.CloseAsync(); await executor.OpenAsync();
        var peer=tls.Client.GetCertHash(HashAlgorithmName.SHA256);
        Guid operation; string fingerprint;
        await using (var command=new NpgsqlCommand("SELECT operation_id,binding_fingerprint FROM platform.installation_credential_intents WHERE tenant_id=$1 AND generation_id=$2 AND purpose='challenge'",owner))
        {
            command.Parameters.AddWithValue(tenant); command.Parameters.AddWithValue(generation);
            await using var row=await command.ExecuteReaderAsync(); Assert.True(await row.ReadAsync());
            operation=row.GetGuid(0); fingerprint=row.GetString(1);
        }
        using var scoped=new VaultKv2SecretStore(vaultServer.Endpoint,"fixture",await vaultServer.CreateChallengeReaderAsync(operation,generation),allowInsecureLoopback:true);
        using var http=new InstallationActivationHttpClient(fixture.Certificate);
        var runtime=new EnrolledInstallationPreflight.Runtime(executor,issuerReader,[tls.Root],http,scoped,issuer);
        Task<EnrolledInstallationPreflight?> Enroll()=>EnrolledInstallationPreflight.EnrollAsync(owner,tenant,installation,work,lease,generation,
            role,issuerRole,db.ApplicationRole,peer,runtime,default);
        async Task WaitForBlock(int waiter,int blocker)
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (await Exec(admin,"SELECT $2=ANY(pg_blocking_pids($1))",waiter,blocker) is not true)
                await Task.Delay(25,timeout.Token);
        }
        const string activate="UPDATE platform.installations SET phase='active',active_generation_id=$3,last_health_at=clock_timestamp() WHERE tenant_id=$1 AND id=$2 RETURNING true";
        await using var writer=new NpgsqlConnection(db.MigrationConnectionString);
        await writer.OpenAsync();
        await Exec(writer,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        await using var control=new NpgsqlConnection(db.MigrationConnectionString);
        await control.OpenAsync();
        await using (var pause=await control.BeginTransactionAsync())
        await using (var pending=await writer.BeginTransactionAsync())
        {
            await Exec(control,"LOCK TABLE platform.activation_challenge_delegations IN SHARE MODE");
            var enrolling=Enroll();
            await WaitForBlock(owner.ProcessID,control.ProcessID);
            var activating=Exec(writer,activate,tenant,installation,generation);
            await WaitForBlock(writer.ProcessID,owner.ProcessID);
            await pause.CommitAsync();
            Assert.Null(await enrolling); // missing delivery rolls enrollment back
            Assert.Equal(true,await activating);
            await pending.RollbackAsync();
        }
        const string readHold="SELECT activation_hold FROM platform.installations WHERE tenant_id=$1 AND id=$2";
        Assert.Equal(DBNull.Value,await Exec(owner,readHold,tenant,installation));
        var target=new Uri(fixture.Origin,"/.well-known/crm-installation-challenge");
        var descriptor=string.Join("\n","crm-demo-binding-v1",tenant,installation,generation,operation,"1",fingerprint,await vault.ReadProviderPinAsync(default),target.AbsoluteUri);
        var directory=Directory.CreateTempSubdirectory("crm-combined-preflight-").FullName;
        try
        {
            var start=new System.Diagnostics.ProcessStartInfo("/usr/bin/python3") {RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(var arg in new[]{Path.Combine(fixture.Repository,"tests/Integration/delivery-sshd-fixture.py"),directory,
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(descriptor))),fixture.Address.ToString()}) start.ArgumentList.Add(arg);
            using var sshd=System.Diagnostics.Process.Start(start)!;
            try
            {
                var port=int.Parse((await sshd.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!);
                using (var ready=new TcpClient())
                {
                    for (var attempt=0;;attempt++)
                    {
                        try { await ready.ConnectAsync(fixture.Address,port); break; }
                        catch(SocketException) when(attempt<20) { await Task.Delay(50); }
                    }
                }
                var recipient=new InstallationSshRecipient(target,fixture.Address,port,Environment.UserName,Path.Combine(directory,"client"),
                    Path.Combine(directory,"known"),[System.Net.IPNetwork.Parse(fixture.Address+"/32")]);
                var delivered=await InstallationCredentialDelivery.DeliverAsync(owner,tenant,installation,work,lease,"issuer","subject",vault,recipient,Guid.NewGuid(),default);
                Assert.True(delivered.Confirmed);
                await using (var first=await writer.BeginTransactionAsync())
                {
                    Assert.Equal(true,await Exec(writer,activate,tenant,installation,generation));
                    var waiting=Enroll();
                    await WaitForBlock(owner.ProcessID,writer.ProcessID);
                    await first.CommitAsync();
                    Assert.Null(await waiting);
                }
                // Reset only the disposable active fixture to exercise the opposite outcome.
                await Exec(writer,"UPDATE platform.installations SET phase='activating',active_generation_id=NULL,last_health_at=NULL WHERE tenant_id=$1 AND id=$2",tenant,installation);
                // Pause real enrollment after it has locked the installation row, before minting its grant.
                await using var pause=await control.BeginTransactionAsync();
                await Exec(control,"LOCK TABLE platform.activation_challenge_delegations IN SHARE MODE");
                var enrolling=Enroll();
                await WaitForBlock(owner.ProcessID,control.ProcessID);
                var activating=Exec(writer,activate,tenant,installation,generation);
                await WaitForBlock(writer.ProcessID,owner.ProcessID);
                await pause.CommitAsync();
                using var preflight=await enrolling; Assert.NotNull(preflight);
                var rejected=await Assert.ThrowsAsync<PostgresException>(()=>activating);
                Assert.Equal("INSTALL_ACTIVATION_BARRIERS_PENDING",rejected.MessageText);
                var hold=Assert.IsType<Guid>(await Exec(owner,readHold,tenant,installation));
                var clear=await Assert.ThrowsAsync<PostgresException>(()=>Exec(owner,
                    "UPDATE platform.installations SET activation_hold=NULL WHERE tenant_id=$1 AND id=$2",tenant,installation));
                Assert.Equal("INSTALL_ACTIVATION_BARRIERS_PENDING",clear.MessageText);
                await fixture.ManifestServer.StopAsync();
                using var expected=await vault.ReadExactAsync(new(operation,generation,"challenge",fingerprint),1,default);
                var dll=Path.Combine(fixture.Repository,"examples/demo-module/bin/Release/net10.0/DemoModule.dll");
                var observations=Path.Combine(directory,"receiver-observations");
                await File.WriteAllTextAsync(observations,"");
                async Task RequireFailure(HttpClient client,string reason,bool expectHealth)
                {
                    using var ready=await client.GetAsync("/health");
                    Assert.Equal(HttpStatusCode.OK,ready.StatusCode);
                    var prior=File.ReadAllLines(observations).Count(line=>line=="GET "+fixture.SignedHealthPath);
                    var issuerCalls=introspectionCount();
                    using var grant=await Enroll(); Assert.NotNull(grant);
                    const string audits="SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2";
                    var before=await Exec(owner,audits,tenant,installation);
                    var failure=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>tls.ExchangeAsync(tls.Client,tls.ServerFingerprint,
                        (stream,ct)=>grant.RunAsync(stream,tokens,ct)));
                    Assert.Equal(reason,failure.Reason);
                    Assert.Equal(issuerCalls,introspectionCount());
                    Assert.Equal(prior+(expectHealth?1:0),File.ReadAllLines(observations).Count(line=>line=="GET "+fixture.SignedHealthPath));
                    var challenge=Assert.IsType<Guid>(await Exec(owner,"SELECT g.issued FROM platform.activation_challenge_delegations g JOIN platform.installation_challenges c ON (c.id,c.tenant_id,c.generation)=(g.issued,g.tenant_id,g.generation) WHERE g.id=$1 AND g.tenant_id=$2 AND g.installation_id=$3 AND g.generation=$4 AND c.consumed_at IS NULL",failure.CorrelationId,tenant,installation,generation));
                    Assert.Single(File.ReadAllLines(observations),line=>line==challenge.ToString("D"));
                    Assert.Equal(true,await Exec(owner,"SELECT phase='activating' AND active_generation_id IS NULL FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
                    Assert.Equal(before,await Exec(owner,audits,tenant,installation));
                }
                await IndependentReceiverTests.WithHttpsReceiverAsync(dll,directory,fixture.Origin,fixture.Certificate,installation,
                    fixture.ManifestHash,Path.Combine(directory,"challenge.key"),expected.Bytes,async client=>
                {
                    const string audits="SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2";
                    var baselineAudit=await Exec(owner,audits,tenant,installation);
                    var pending=await tls.ExchangeAsync(tls.Client,tls.ServerFingerprint,(stream,ct)=>
                        preflight.RunAsync(stream,tokens,ct));
                    Assert.Equal("INSTALL_ACTIVATION_BARRIERS_PENDING",pending.Reason);
                    Assert.NotEqual(Guid.Empty,pending.Correlation);
                    await using (var attempt=await owner.BeginTransactionAsync())
                    {
                        Assert.Equal(true,await Exec(owner,"UPDATE platform.installation_challenges SET consumed_at=clock_timestamp() WHERE tenant_id=$1 AND id=$2 RETURNING true",tenant,pending.Challenge));
                        var blocked=await Assert.ThrowsAsync<PostgresException>(()=>Exec(owner,
                            "UPDATE platform.installations SET phase='active',active_generation_id=$3,last_health_at=clock_timestamp() WHERE tenant_id=$1 AND id=$2",
                            tenant,installation,generation));
                        Assert.Equal("INSTALL_ACTIVATION_BARRIERS_PENDING",blocked.MessageText);
                        await attempt.RollbackAsync();
                    }
                    Assert.Equal(true,await Exec(owner,"SELECT consumed_at IS NULL FROM platform.installation_challenges WHERE tenant_id=$1 AND installation_id=$2 AND generation=$3 AND id=$4",tenant,installation,generation,pending.Challenge));
                    Assert.Equal(true,await Exec(owner,"SELECT phase='activating' AND active_generation_id IS NULL FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
                    using var another=await Enroll(); Assert.NotNull(another);
                    Assert.Equal(hold,await Exec(owner,readHold,tenant,installation));
                    const string issuedCount="SELECT count(*) FROM platform.installation_challenges WHERE tenant_id=$1 AND installation_id=$2 AND generation=$3";
                    var beforeRejected=await Exec(owner,issuedCount,tenant,installation,generation);
                    var refused=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>tls.ExchangeAsync(tls.Client,tls.ServerFingerprint,(stream,ct)=>
                        another.RunAsync(stream,[tokens[0]],ct)));
                    Assert.Equal("INSTALL_ISSUER_OBSERVATION_DENIED",refused.Reason);
                    Assert.NotEqual(Guid.Empty,refused.CorrelationId);
                    Assert.Equal(beforeRejected,await Exec(owner,issuedCount,tenant,installation,generation));
                    Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_challenges WHERE tenant_id=$1 AND installation_id=$2 AND generation=$3 AND consumed_at IS NOT NULL",tenant,installation,generation));
                    Assert.Equal(baselineAudit,await Exec(owner,audits,tenant,installation));
                    using var action=await client.PostAsJsonAsync("api/v1/actions/echo",new {});
                    Assert.Equal(HttpStatusCode.ServiceUnavailable,action.StatusCode);
                    await File.WriteAllTextAsync(observations+".unhealthy","");
                    try { await RequireFailure(client,"INSTALL_HEALTH_UNAVAILABLE",true); }
                    finally { File.Delete(observations+".unhealthy"); }
                },observations,fixture.SignedHealthPath);
                var wrongKey=RandomNumberGenerator.GetBytes(32);
                var wrongFile=Path.Combine(directory,"wrong-receiver-key");
                try
                {
                    using (var output=new FileStream(wrongFile,new FileStreamOptions {Mode=FileMode.CreateNew,Access=FileAccess.Write,
                        UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite})) await output.WriteAsync(wrongKey);
                    await IndependentReceiverTests.WithHttpsReceiverAsync(dll,directory,fixture.Origin,fixture.Certificate,installation,
                        fixture.ManifestHash,wrongFile,wrongKey,client=>RequireFailure(client,"INSTALL_CHALLENGE_RESPONSE_DENIED",false),
                        observations,fixture.SignedHealthPath);
                }
                finally { CryptographicOperations.ZeroMemory(wrongKey); }
            }
            finally { if (!sshd.HasExited) sshd.Kill(entireProcessTree:true); await sshd.WaitForExitAsync(); }
        }
        finally { Directory.Delete(directory,true); }
    }

    private async Task<NpgsqlConnection> CreateAuthorityLoginAsync(string role)
    {
        var password = Guid.NewGuid().ToString("N");
        await Exec(admin, $"CREATE ROLE {PostgresFixture.Quote(role)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS");
        await Exec(admin, $"GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(role)}");
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) {
            Username=role, Password=password, Pooling=false
        }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private async Task CheckAuthorityLeaseBindingAsync(Guid installation)
    {
        const string claimSql = "SELECT claim_token FROM platform.claim_bound_issuer_preparation($1)";
        const string readSql = "SELECT actor_subject FROM platform.resolve_issuer_authority_lease($1,$2,$3,$4,$5)";
        await using var tls = await IssuerAuthorityTlsFixture.StartAsync();
        tls.PrimeCurrentCrl();
        var peer = tls.Client.GetCertHash(HashAlgorithmName.SHA256);
        var otherPeer = tls.Other.GetCertHash(HashAlgorithmName.SHA256);
        var peerRole = "issuer_peer_" + Guid.NewGuid().ToString("N");
        var authorityRole = "issuer_auth_" + Guid.NewGuid().ToString("N");
        await using var claimant = await CreateAuthorityLoginAsync(peerRole);
        await using var authority = await CreateAuthorityLoginAsync(authorityRole);
        await DatabaseRoleGrants.ApplyIssuerAuthorityClaimantAsync(owner,peerRole,db.ApplicationRole,default);
        await DatabaseRoleGrants.ApplyIssuerAuthorityReaderAsync(owner,authorityRole,db.ApplicationRole,default);
        var wrongInstallation = Guid.NewGuid();
        await Exec(owner,"SELECT platform.create_tenant_with_owner($1,'Another','issuer','subject','fixture')",other);
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",other.ToString());
        await Exec(owner,"INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)",other,wrongInstallation,Guid.NewGuid(),Guid.NewGuid());
        var otherWork = Guid.NewGuid();
        await Exec(owner,"INSERT INTO platform.installation_work(tenant_id,id,installation_id) VALUES($1,$2,$3)",other,otherWork,wrongInstallation);
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        await Exec(owner,"UPDATE platform.installation_work SET state='pending',lease_until=NULL,next_attempt_at=clock_timestamp() WHERE tenant_id=$1 AND id=$2",tenant,work);
        Assert.Null(await Exec(claimant,claimSql,tenant));
        await Exec(owner,"INSERT INTO platform.issuer_authority_enrollments(tenant_id,login_oid,login_name,cert_sha256) SELECT $1,oid,rolname,$3 FROM pg_roles WHERE rolname=$2",tenant,peerRole,peer);
        long uncommitted;
        await using (var pending = await claimant.BeginTransactionAsync())
        {
            uncommitted = Assert.IsType<long>(await Exec(claimant,claimSql,tenant));
            await using var change = await owner.BeginTransactionAsync();
            await Exec(owner,"SET LOCAL lock_timeout='1500ms'");
            Assert.Equal(true,await Exec(owner,"UPDATE platform.issuer_authority_enrollments SET revoked_at=clock_timestamp() WHERE tenant_id=$1 AND login_name=$2 RETURNING revoked_at IS NOT NULL",tenant,peerRole));
            await change.CommitAsync();
            await pending.CommitAsync();
        }
        Assert.Null(await Exec(authority,readSql,tenant,installation,work,uncommitted,peer));
        await Exec(owner,"UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",tenant,work);
        await Exec(owner,"INSERT INTO platform.issuer_authority_enrollments(tenant_id,login_oid,login_name,cert_sha256) SELECT $1,oid,rolname,$3 FROM pg_roles WHERE rolname=$2",tenant,peerRole,peer);
        var token = Assert.IsType<long>(await Exec(claimant,claimSql,tenant));
        var request = IssuerAuthorityRequest.Parse(JsonSerializer.SerializeToUtf8Bytes(new {
            tenantId=tenant, installationId=installation, workId=work, leaseToken=token, operation="prepare", correlationId=Guid.NewGuid()
        }));
        Task<IssuerAuthorityLeaseEvidence> Lookup(X509Certificate2 client) => tls.ExchangeAsync(client,tls.ServerFingerprint,
            (stream,ct) => IssuerAuthorityLeaseReader.ResolveAsync(authority,authorityRole,db.ApplicationRole,request,stream,[tls.Root],ct));
        var evidence = await Lookup(tls.Client);
        Assert.Equal("issuer",evidence.ActorIssuer);
        Assert.Equal("subject",evidence.ActorSubject);
        Assert.NotEqual(Guid.Empty,evidence.ClaimCorrelation);
        var wrongIdentity = await Assert.ThrowsAsync<BootstrapProcessingException>(() => Lookup(tls.Other));
        Assert.Equal("INSTALL_ISSUER_LEASE_INVALID",wrongIdentity.Reason);
        Assert.Equal(request.Correlation,wrongIdentity.CorrelationId);
        Assert.Null(await Exec(claimant,claimSql,tenant));
        Assert.Null(await Exec(claimant,claimSql,other));
        Assert.Equal("subject",await Exec(authority,readSql,tenant,installation,work,token,peer));
        Assert.Null(await Exec(authority,readSql,tenant,installation,work,token,otherPeer));
        Assert.Null(await Exec(authority,readSql,other,wrongInstallation,otherWork,token,peer));
        Assert.Null(await Exec(authority,readSql,tenant,wrongInstallation,work,token,peer));
        Assert.Null(await Exec(authority,readSql,tenant,installation,work,token+1,peer));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,(await Assert.ThrowsAsync<PostgresException>(() =>
            Exec(claimant,readSql,tenant,installation,work,token,peer))).SqlState);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,(await Assert.ThrowsAsync<PostgresException>(() =>
            Exec(authority,claimSql,tenant))).SqlState);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,(await Assert.ThrowsAsync<PostgresException>(() =>
            Exec(authority,"SELECT cert_sha256 FROM platform.issuer_authority_enrollments"))).SqlState);
        Assert.Equal("inactive",await Exec(owner,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject' RETURNING status",tenant));
        Assert.Null(await Exec(authority,readSql,tenant,installation,work,token,peer));
        Assert.Equal("active",await Exec(owner,"UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject' RETURNING status",tenant));
        await Exec(owner,"UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",tenant,work);
        Assert.Null(await Exec(authority,readSql,tenant,installation,work,token,peer));
        var fresh = Assert.IsType<long>(await Exec(claimant,claimSql,tenant));
        Assert.True(fresh>token);
        Assert.Null(await Exec(authority,readSql,tenant,installation,work,token,peer));
        Assert.Equal("subject",await Exec(authority,readSql,tenant,installation,work,fresh,peer));
        var baselineTrust = Assert.IsType<long>(await Exec(owner,"SELECT revision FROM platform.installation_trust_head WHERE singleton"));
        Assert.Equal(baselineTrust+1,await Exec(owner,"UPDATE platform.installation_trust_head SET revision=revision+1 WHERE singleton RETURNING revision"));
        Assert.Null(await Exec(authority,readSql,tenant,installation,work,fresh,peer));
        Assert.Equal(baselineTrust,await Exec(owner,"UPDATE platform.installation_trust_head SET revision=$1 WHERE singleton RETURNING revision",baselineTrust));
        await Exec(owner,"UPDATE platform.issuer_authority_enrollments SET revoked_at=clock_timestamp() WHERE tenant_id=$1 AND login_name=$2 AND revoked_at IS NULL",tenant,peerRole);
        Assert.Null(await Exec(authority,readSql,tenant,installation,work,fresh,peer));
    }

    [Fact]
    public async Task Schema_work_claim_is_tenant_phase_and_lease_fenced()
    {
        var installation = (Guid)(await Exec(owner, "SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2", tenant, work))!;
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_schema_work(uuid) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        async Task<object?> Claim(Guid selected) => await Exec(admin, "SELECT claim_token FROM platform.claim_installation_schema_work($1)", selected);
        Assert.Null(await Claim(tenant));
        await Exec(owner, "UPDATE platform.installations SET phase='awaiting_egress_consent' WHERE tenant_id=$1 AND id=$2", tenant, installation);
        Assert.Null(await Claim(tenant));
        await Exec(owner, "UPDATE platform.installations SET phase='fetching_schemas' WHERE tenant_id=$1 AND id=$2", tenant, installation);
        Assert.Null(await Claim(other));
        var first = Assert.IsType<long>(await Claim(tenant));
        Assert.Null(await Claim(tenant));
        var downgrade = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128250000_InstallationConsentIdentity"));
        Assert.Contains("forward fix", downgrade.MessageText);
        await Exec(owner, "UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2", tenant, work);
        Assert.True(Assert.IsType<long>(await Claim(tenant)) > first);
        await Exec(owner, "UPDATE platform.installations SET phase='uninstalled' WHERE tenant_id=$1 AND id=$2", tenant, installation);
        await Exec(owner, "UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2", tenant, work);
        Assert.Null(await Claim(tenant));
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => Exec(app, "SELECT * FROM platform.claim_installation_schema_work($1)", tenant))).SqlState);
    }
    [Fact]
    public async Task Schema_work_heartbeat_requires_current_live_lease()
    {
        var installation = (Guid)(await Exec(owner, "SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2", tenant, work))!;
        await Exec(owner, "UPDATE platform.installations SET phase='fetching_schemas' WHERE tenant_id=$1 AND id=$2", tenant, installation);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_schema_work(uuid),platform.heartbeat_installation_schema_work(uuid,uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = Assert.IsType<long>(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_schema_work($1)", tenant));
        async Task<object?> Beat(Guid selected, long value) => await Exec(admin, "SELECT platform.heartbeat_installation_schema_work($1,$2,$3)", selected, work, value);
        Assert.Equal(false, await Beat(other,token));
        Assert.Equal(false, await Beat(tenant,token+1));
        Assert.Equal(true, await Beat(tenant,token));
        await Exec(owner, "UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2", tenant, work);
        Assert.Equal(false, await Beat(tenant,token));
        token = Assert.IsType<long>(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_schema_work($1)", tenant));
        await Exec(owner, "UPDATE platform.installations SET phase='uninstalled' WHERE tenant_id=$1 AND id=$2", tenant, installation);
        Assert.Equal(false, await Beat(tenant,token));
    }
    [Fact]
    public async Task Schema_work_failure_is_fenced_and_retries_only_transient_errors()
    {
        var installation = (Guid)(await Exec(owner, "SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2", tenant, work))!;
        await Exec(owner, "UPDATE platform.installations SET phase='fetching_schemas' WHERE tenant_id=$1 AND id=$2", tenant, installation);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_schema_work(uuid),platform.fail_installation_schema_work(uuid,uuid,bigint,text) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = Assert.IsType<long>(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_schema_work($1)", tenant));
        async Task<object?> Fail(Guid selected, long value, string reason) => await Exec(admin, "SELECT platform.fail_installation_schema_work($1,$2,$3,$4)", selected, work, value, reason);
        Assert.Equal(false, await Fail(other,token,"INSTALL_FETCH_TIMEOUT"));
        Assert.Equal(false, await Fail(tenant,token+1,"INSTALL_FETCH_TIMEOUT"));
        Assert.Equal(false, await Fail(tenant,token,"unexpected"));
        Assert.Equal(true, await Fail(tenant,token,"INSTALL_FETCH_TIMEOUT"));
        Assert.Equal("pending", await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
        await Exec(owner, "UPDATE platform.installation_work SET next_attempt_at=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",tenant,work);
        token = Assert.IsType<long>(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_schema_work($1)", tenant));
        Assert.Equal(true, await Fail(tenant,token,"INSTALL_MANIFEST_INVALID"));
        Assert.Equal("failed", await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        Assert.Equal("INSTALL_MANIFEST_INVALID", await Exec(owner,"SELECT failure_reason FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
    }
    [Fact]
    public async Task Schema_work_expiration_records_exhaustion_without_stealing_live_lease()
    {
        var installation = (Guid)(await Exec(owner, "SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work))!;
        await Exec(owner, "UPDATE platform.installations SET phase='fetching_schemas' WHERE tenant_id=$1 AND id=$2",tenant,installation);
        await Exec(owner, "UPDATE platform.installation_work SET state='leased',attempt=12,claim_token=1,lease_until=clock_timestamp()+interval '1 minute' WHERE tenant_id=$1 AND id=$2",tenant,work);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.expire_installation_schema_work(uuid) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        Assert.Equal(false, await Exec(admin,"SELECT platform.expire_installation_schema_work($1)",tenant));
        Assert.Equal(false, await Exec(admin,"SELECT platform.expire_installation_schema_work($1)",other));
        await Exec(owner, "UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",tenant,work);
        Assert.Equal(true, await Exec(admin,"SELECT platform.expire_installation_schema_work($1)",tenant));
        Assert.Equal("INSTALL_RETRY_EXHAUSTED", await Exec(owner,"SELECT failure_reason FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        Assert.Equal("failed", await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
    }
    [Fact]
    public async Task Schema_worker_scan_claims_committed_work_and_records_failures()
    {
        await Exec(owner, "UPDATE platform.installations SET phase='fetching_schemas' WHERE tenant_id=$1", tenant);
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_schema_work(uuid),platform.fail_installation_schema_work(uuid,uuid,bigint,text),platform.expire_installation_schema_work(uuid) TO {PostgresFixture.Quote(workerRole)}");
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = workerRole, Password = workerPassword, Pooling = false }.ConnectionString;
        await using var worker = NpgsqlDataSource.Create(connectionString);
        var called = false;
        async Task Handle(Guid selected, Guid item, long token, Guid correlation, CancellationToken ct)
        {
            called = true;
            Assert.Equal("leased", await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",selected,item));
            throw new BootstrapProcessingException("INSTALL_MANIFEST_INVALID",correlation,new InvalidDataException());
        }
        await InstallationWorkerScan.ScanAsync(worker,null,100,Handle,Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,default,schemaWork:true);
        Assert.True(called);
        Assert.Equal("failed", await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
        Assert.Equal("INSTALL_MANIFEST_INVALID", await Exec(owner,"SELECT failure_reason FROM platform.installations WHERE tenant_id=$1",tenant));
    }
    [Fact]
    public async Task Bounded_worker_scan_advances_wraps_and_claims_work_once()
    {
        await Exec(owner, "SELECT platform.create_tenant_with_owner($1,'Second','issuer','subject','correlation')", other);
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = workerRole, Password = workerPassword, Pooling = false }.ConnectionString;
        await using var worker = NpgsqlDataSource.Create(connectionString);
        var claims = new List<(Guid Tenant, Guid Work, long Token)>();
        async Task Handle(Guid selected, Guid item, long claim, Guid correlation, CancellationToken ct) { Assert.NotEqual(Guid.Empty, correlation); Assert.Equal("leased", await Exec(owner, "SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2", selected, item)); claims.Add((selected, item, claim)); }
        var cursor = await InstallationWorkerScan.ScanAsync(worker, null, 1, Handle, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
        Assert.NotNull(cursor);
        cursor = await InstallationWorkerScan.ScanAsync(worker, cursor, 1, Handle, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
        Assert.NotNull(cursor);
        cursor = await InstallationWorkerScan.ScanAsync(worker, cursor, 1, Handle, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
        Assert.Null(cursor);
        cursor = await InstallationWorkerScan.ScanAsync(worker, cursor, 1, Handle, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
        Assert.NotNull(cursor);
        var claim = Assert.Single(claims);
        Assert.Equal(tenant, claim.Tenant); Assert.Equal(work, claim.Work); Assert.True(claim.Token > 0);
    }
    [Fact]
    public async Task Worker_source_lookup_is_lease_actor_and_tenant_fenced()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.get_installation_work_source(uuid,uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        Assert.Equal("https://module.example/manifest.json", await Exec(admin, "SELECT manifest_url FROM platform.get_installation_work_source($1,$2,$3)", tenant, work, token));
        Assert.Null(await Exec(admin, "SELECT manifest_url FROM platform.get_installation_work_source($1,$2,$3)", other, work, token));
        Assert.Null(await Exec(admin, "SELECT manifest_url FROM platform.get_installation_work_source($1,$2,$3)", tenant, work, token + 1));
        await Exec(owner, "UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        Assert.Null(await Exec(admin, "SELECT manifest_url FROM platform.get_installation_work_source($1,$2,$3)", tenant, work, token));
        await Exec(owner, "UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        await Exec(owner, "UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2", tenant, work);
        Assert.Null(await Exec(admin, "SELECT manifest_url FROM platform.get_installation_work_source($1,$2,$3)", tenant, work, token));
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        var denied = await Assert.ThrowsAsync<PostgresException>(() => Exec(app, "SELECT * FROM platform.get_installation_work_source($1,$2,$3)", tenant, work, token));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default));
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.get_installation_work_source(uuid,uuid,bigint) TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema: true));
    }
    [Theory]
    [InlineData("INSTALL_FETCH_TIMEOUT", "pending")]
    [InlineData("INSTALL_MANIFEST_INVALID", "failed")]
    [InlineData("INSTALL_SIGNATURE_INVALID", "failed")]
    [InlineData("INSTALL_BOOTSTRAP_FAILED", "failed")]
    [InlineData("INSTALL_PERMIT_ISSUE_UNKNOWN", "leased")]
    [InlineData("INSTALL_PERMIT_COMMIT_UNKNOWN", "leased")]
    public async Task Worker_scan_retries_failed_tenant_and_continues_page(string reason, string expectedState)
    {
        await Exec(owner, "SELECT platform.create_tenant_with_owner($1,'Second','issuer','subject','correlation')", other);
        await Exec(owner, "SELECT set_config('crm.tenant_id',$1,false)", other.ToString());
        var installation = Guid.NewGuid(); var otherWork = Guid.NewGuid();
        await Exec(owner, "INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)", other, installation, Guid.NewGuid(), Guid.NewGuid());
        await Exec(owner, "INSERT INTO platform.installation_work(tenant_id,id,installation_id) VALUES($1,$2,$3)", other, otherWork, installation);
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = workerRole, Password = workerPassword, Pooling = false }.ConnectionString;
        await using var worker = NpgsqlDataSource.Create(connectionString);
        var seen = new List<Guid>();
        Task Handle(Guid selected, Guid item, long claim, Guid correlation, CancellationToken ct)
        {
            seen.Add(selected);
            if (seen.Count == 1)
            {
                var failure = new InvalidOperationException(reason);
                var classified = reason.StartsWith("INSTALL_PERMIT_",StringComparison.Ordinal) ? BootstrapFailureClassification.Reason(failure) : reason;
                throw new BootstrapProcessingException(classified, correlation, failure);
            }
            return Task.CompletedTask;
        }
        var cursor = await InstallationWorkerScan.ScanAsync(worker, null, 100, Handle, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
        Assert.NotNull(cursor); Assert.Equal(2, seen.Count);
        await Exec(owner, "SELECT set_config('crm.tenant_id',$1,false)", seen[0].ToString());
        Assert.Equal(expectedState, await Exec(owner, "SELECT state FROM platform.installation_work WHERE tenant_id=$1", seen[0]));
        if (reason == "INSTALL_BOOTSTRAP_FAILED")
        {
            Assert.Equal("INSTALL_INTERNAL_ERROR", await Exec(owner, "SELECT failure_reason FROM platform.installations WHERE tenant_id=$1", seen[0]));
            var blocked = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128210000_InstallationBootstrapCapability"));
            Assert.Contains("forward fix", blocked.MessageText);
            Assert.Equal("INSTALL_INTERNAL_ERROR", await Exec(owner, "SELECT failure_reason FROM platform.installations WHERE tenant_id=$1", seen[0]));
        }
    }
    [Fact]
    public async Task Worker_scan_never_invokes_callback_when_claim_commit_fails()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        await Exec(owner, "CREATE FUNCTION platform.test_claim_commit_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.state='leased' THEN RAISE EXCEPTION 'injected'; END IF; RETURN NEW; END $$");
        await Exec(owner, "CREATE CONSTRAINT TRIGGER test_claim_commit_failure AFTER UPDATE ON platform.installation_work DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION platform.test_claim_commit_failure()");
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = workerRole, Password = workerPassword, Pooling = false }.ConnectionString;
        await using var worker = NpgsqlDataSource.Create(connectionString); var called = false;
        var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationWorkerScan.ScanAsync(worker, null, 100, (_, _, _, _, _) => { called = true; return Task.CompletedTask; }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default));
        Assert.Equal("INSTALL_COMMIT_UNKNOWN", error.Reason); Assert.NotEqual(Guid.Empty, error.CorrelationId);
        Assert.False(called);
        Assert.Equal("pending", await Exec(owner, "SELECT state FROM platform.installation_work WHERE tenant_id=$1", tenant));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Schema_worker_heartbeat_renews_or_rejects_before_processing(bool uninstall)
    {
        await Exec(owner, "UPDATE platform.installations SET phase='fetching_schemas' WHERE tenant_id=$1", tenant);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_schema_work(uuid),platform.heartbeat_installation_schema_work(uuid,uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = workerRole, Password = workerPassword, Pooling = false }.ConnectionString;
        await using var source = NpgsqlDataSource.Create(connectionString);
        await using var worker = await source.OpenConnectionAsync();
        var token = Assert.IsType<long>(await Exec(worker, "SELECT claim_token FROM platform.claim_installation_schema_work($1)", tenant));
        if (uninstall) await Exec(owner, "UPDATE platform.installations SET phase='uninstalled' WHERE tenant_id=$1", tenant);
        var called = false;
        async Task Work(CancellationToken ct) { called = true; await Task.Delay(150,ct); }
        if (uninstall)
        {
            var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationLeaseHeartbeat.RunAsync(source,tenant,work,token,Guid.NewGuid(),TimeSpan.FromMilliseconds(50),Work,default,schemaWork:true));
            Assert.Equal("INSTALL_LEASE_LOST", error.Reason);
            Assert.False(called);
        }
        else
        {
            await InstallationLeaseHeartbeat.RunAsync(source,tenant,work,token,Guid.NewGuid(),TimeSpan.FromMilliseconds(50),Work,default,schemaWork:true);
            Assert.True(called);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_heartbeat_renews_live_lease_and_cancels_when_uninstalled(bool uninstall)
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = workerRole, Password = workerPassword, Pooling = false }.ConnectionString;
        await using var source = NpgsqlDataSource.Create(connectionString);
        await using var worker = await source.OpenConnectionAsync();
        var token = (long)(await Exec(worker, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        var before = (DateTime)(await Exec(owner, "SELECT lease_until FROM platform.installation_work WHERE tenant_id=$1", tenant))!;
        if (uninstall) await Exec(owner, "UPDATE platform.installations SET phase='uninstalled' WHERE tenant_id=$1", tenant);
        async Task Work(CancellationToken ct) { await Task.Delay(350, ct); }
        if (uninstall)
        {
            var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationLeaseHeartbeat.RunAsync(source, tenant, work, token, Guid.NewGuid(), TimeSpan.FromMilliseconds(50), Work, default));
            Assert.Equal("INSTALL_LEASE_LOST", error.Reason);
        }
        else
        {
            await InstallationLeaseHeartbeat.RunAsync(source, tenant, work, token, Guid.NewGuid(), TimeSpan.FromMilliseconds(50), Work, default);
            var after = (DateTime)(await Exec(owner, "SELECT lease_until FROM platform.installation_work WHERE tenant_id=$1", tenant))!;
            Assert.True(after > before);
        }
    }
    [Fact]
    public async Task Worker_heartbeat_preserves_commit_unknown_when_lease_loss_cancels_operation()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = workerRole, Password = workerPassword, Pooling = false }.ConnectionString;
        await using var source = NpgsqlDataSource.Create(connectionString); await using var worker = await source.OpenConnectionAsync();
        var token = (long)(await Exec(worker, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        var correlation = Guid.NewGuid();
        async Task Work(CancellationToken ct) { await Exec(owner, "UPDATE platform.installations SET phase='uninstalled' WHERE tenant_id=$1", tenant); try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN", correlation, new IOException("uncertain")); } }
        var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationLeaseHeartbeat.RunAsync(source, tenant, work, token, correlation, TimeSpan.FromMilliseconds(50), Work, default));
        Assert.Equal("INSTALL_COMMIT_UNKNOWN", error.Reason); Assert.Equal(correlation, error.CorrelationId);
    }
    [Fact]
    public async Task Worker_heartbeat_times_out_blocked_database_and_cancels_operation()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = workerRole, Password = workerPassword, Pooling = false }.ConnectionString;
        await using var source = NpgsqlDataSource.Create(connectionString); await using var worker = await source.OpenConnectionAsync();
        var token = (long)(await Exec(worker, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        NpgsqlTransaction? locked = null; var cancelled = false;
        async Task Work(CancellationToken ct) { locked = await owner.BeginTransactionAsync(); await Exec(owner, "SELECT id FROM platform.installations WHERE tenant_id=$1 FOR UPDATE", tenant); try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { cancelled = true; throw; } }
        var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationLeaseHeartbeat.RunAsync(source, tenant, work, token, Guid.NewGuid(), TimeSpan.FromMilliseconds(50), Work, default, TimeSpan.FromMilliseconds(150)).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("INSTALL_LEASE_UNAVAILABLE", error.Reason); Assert.True(cancelled);
        Assert.NotNull(locked); await locked.RollbackAsync(); await locked.DisposeAsync();
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_heartbeat_requires_fresh_lease_before_callback(bool blocked)
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = workerRole, Password = workerPassword, Pooling = false }.ConnectionString;
        await using var source = NpgsqlDataSource.Create(connectionString); await using var worker = await source.OpenConnectionAsync();
        var token = (long)(await Exec(worker, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        NpgsqlTransaction? tx = null;
        if (blocked) { tx = await owner.BeginTransactionAsync(); await Exec(owner, "SELECT id FROM platform.installations WHERE tenant_id=$1 FOR UPDATE", tenant); }
        else await Exec(owner, "UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1", tenant);
        var called = false; var correlation = Guid.NewGuid();
        var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationLeaseHeartbeat.RunAsync(source, tenant, work, token, correlation, TimeSpan.FromMilliseconds(50), _ => { called = true; return Task.CompletedTask; }, default, TimeSpan.FromMilliseconds(150)).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(blocked ? "INSTALL_LEASE_UNAVAILABLE" : "INSTALL_LEASE_LOST", error.Reason);
        Assert.Equal(correlation, error.CorrelationId); Assert.False(called);
        if (tx is not null) { await tx.RollbackAsync(); await tx.DisposeAsync(); }
    }
    [Theory]
    [InlineData(false, "INSTALL_FAILURE_NOT_RECORDED")]
    [InlineData(true, "INSTALL_FAILURE_STORE_UNAVAILABLE")]
    public async Task Worker_scan_reports_failure_recording_errors_and_continues(bool databaseFailure, string expected)
    {
        await Exec(owner, "SELECT platform.create_tenant_with_owner($1,'Second','issuer','subject','correlation')", other);
        await Exec(owner, "SELECT set_config('crm.tenant_id',$1,false)", other.ToString());
        var installation = Guid.NewGuid();
        await Exec(owner, "INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)", other, installation, Guid.NewGuid(), Guid.NewGuid());
        await Exec(owner, "INSERT INTO platform.installation_work(tenant_id,id,installation_id) VALUES($1,$2,$3)", other, Guid.NewGuid(), installation);
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        if (databaseFailure)
        {
            await Exec(owner, "CREATE FUNCTION platform.test_failure_store_error() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.state='pending' THEN RAISE EXCEPTION 'sensitive-test-value'; END IF; RETURN NEW; END $$");
            await Exec(owner, "CREATE TRIGGER test_failure_store_error BEFORE UPDATE ON platform.installation_work FOR EACH ROW EXECUTE FUNCTION platform.test_failure_store_error()");
        }
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = workerRole, Password = workerPassword, Pooling = false }.ConnectionString;
        await using var worker = NpgsqlDataSource.Create(connectionString); var log = new WorkerLog(); var seen = new List<Guid>(); Guid failedCorrelation = default;
        async Task Handle(Guid selected, Guid item, long claim, Guid correlation, CancellationToken ct)
        {
            seen.Add(selected); if (seen.Count != 1) return;
            failedCorrelation = correlation;
            if (!databaseFailure) { await Exec(owner, "SELECT set_config('crm.tenant_id',$1,false)", selected.ToString()); await Exec(owner, "UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2", selected, item); }
            throw new BootstrapProcessingException("INSTALL_FETCH_TIMEOUT", correlation, new IOException("sensitive-test-value"));
        }
        Assert.NotNull(await InstallationWorkerScan.ScanAsync(worker, null, 100, Handle, log, default));
        Assert.Equal(2, seen.Count); Assert.Contains(log.Messages, m => m.Contains(expected) && m.Contains(failedCorrelation.ToString()));
        Assert.DoesNotContain(log.Messages, m => m.Contains("sensitive-test-value"));
    }
    [Fact]
    public async Task Capability_client_discards_secret_after_unknown_consume_and_never_reuses_object()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.bootstrap_sensitive_logging_safe(),platform.issue_installation_bootstrap_capability(uuid,uuid,bigint,text,text,uuid,bytea),platform.consume_installation_bootstrap_capability(uuid,uuid,uuid,bigint,text,text,uuid,bytea) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length='0'; ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length_on_error='0'");
        await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)",new[] { "https://module.example" },Guid.NewGuid(),0L);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token=(long)(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_work($1)",tenant))!;
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        var opened=0;
        await using var client = new BootstrapCapabilityClient(connectionString,(_,_) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),
            (_,_,_) => { opened++; return Task.FromResult<Stream>(Stream.Null); },
            async (tx,ct) => { await tx.CommitAsync(ct); throw new IOException("simulated lost commit response"); });
        var attempt = await client.IssueAsync(tenant,work,token,"manifest","https://module.example/manifest.json",Guid.NewGuid(),default);
        Assert.NotNull(attempt);
        Assert.DoesNotContain("nonce",attempt.ToString(),StringComparison.OrdinalIgnoreCase);
        var unknown = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(attempt,default));
        Assert.Equal("INSTALL_PERMIT_COMMIT_UNKNOWN",unknown.Message);
        Assert.Equal(0,opened);
        Assert.True(attempt.SecretDiscarded);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(attempt,default));
        Assert.Equal(true,await Exec(owner,"SELECT consumed_at IS NOT NULL AND octet_length(nonce_hash)=32 FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,attempt.PermitId));
    }

    [Fact]
    public async Task Worker_preserves_unknown_reason_after_actual_lost_permit_issuance_commit()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.bootstrap_sensitive_logging_safe(),platform.issue_installation_bootstrap_capability(uuid,uuid,bigint,text,text,uuid,bytea) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length='0'; ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length_on_error='0'");
        await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)",new[] { "https://module.example" },Guid.NewGuid(),0L);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token=(long)(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_work($1)",tenant))!;
        var options=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false,SslMode=SslMode.Disable };
        await using var proxy=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port);
        options.Host="127.0.0.1"; options.Port=proxy.Port;
        var resolved=false;
        Task<IPAddress[]> Resolve(string _,CancellationToken __) { resolved=true; return Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }); }
        await using var capability=new BootstrapCapabilityClient(options.ConnectionString,Resolve);
        var correlation=Guid.NewGuid();
        proxy.DropNextCommitAcknowledgement();
        var error=await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationBootstrapProcessor.ProcessAsync(admin,capability,new SafeFetchClient(Resolve),
            tenant,work,token,"https://module.example/manifest.json",correlation,default));
        Assert.Equal("INSTALL_COMMIT_UNKNOWN",error.Reason); Assert.Equal(correlation,error.CorrelationId);
        Assert.True(proxy.DroppedCommit); Assert.False(resolved);
        Assert.Equal("leased",await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
        Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND work_id=$2 AND consumed_at IS NULL",tenant,work));
    }

    [Fact]
    public async Task Capability_does_not_connect_after_actual_lost_consume_commit_acknowledgement()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.bootstrap_sensitive_logging_safe(),platform.issue_installation_bootstrap_capability(uuid,uuid,bigint,text,text,uuid,bytea),platform.consume_installation_bootstrap_capability(uuid,uuid,uuid,bigint,text,text,uuid,bytea) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length='0'; ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length_on_error='0'");
        await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)",new[] { "https://module.example" },Guid.NewGuid(),0L);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token=(long)(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_work($1)",tenant))!;
        var options=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false,SslMode=SslMode.Disable };
        await using var issuer=new BootstrapCapabilityClient(options.ConnectionString,(_,_) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }));
        using var attempt=await issuer.IssueAsync(tenant,work,token,"manifest","https://module.example/manifest.json",Guid.NewGuid(),default);
        await using var proxy=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port);
        options.Host="127.0.0.1"; options.Port=proxy.Port;
        var opened=0;
        await using var client=new BootstrapCapabilityClient(options.ConnectionString,(_,_) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),
            (_,_,_) => { opened++; return Task.FromResult<Stream>(Stream.Null); });
        proxy.DropNextCommitAcknowledgement();
        var unknown=await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(attempt,default));
        Assert.Equal("INSTALL_PERMIT_COMMIT_UNKNOWN",unknown.Message);
        Assert.True(proxy.DroppedCommit); Assert.Equal(0,opened); Assert.True(attempt.SecretDiscarded);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(attempt,default));
        Assert.Equal(true,await Exec(owner,"SELECT consumed_at IS NOT NULL FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,attempt.PermitId));
    }

    [Fact]
    public async Task Capability_rejects_unsafe_parameter_logging_before_nonce_bind()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.bootstrap_sensitive_logging_safe(),platform.issue_installation_bootstrap_capability(uuid,uuid,bigint,text,text,uuid,bytea),platform.consume_installation_bootstrap_capability(uuid,uuid,uuid,bigint,text,text,uuid,bytea) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length='0'; ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length_on_error='0'");
        await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)",new[] { "https://module.example" },Guid.NewGuid(),0L);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token=(long)(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_work($1)",tenant))!;
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        var opened=0;
        await using var client = new BootstrapCapabilityClient(connectionString,(_,_) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }), (_,_,_) => { opened++; return Task.FromResult<Stream>(Stream.Null); });
        var attempt=await client.IssueAsync(tenant,work,token,"manifest","https://module.example/manifest.json",Guid.NewGuid(),default);
        await using var privileged=new NpgsqlConnection(db.AdminConnectionString); await privileged.OpenAsync();
        await Exec(privileged,$"ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length='-1'");
        var error=await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(attempt,default));
        Assert.Equal("INSTALL_PERMIT_CONFIGURATION_UNSAFE",error.Message);
        Assert.True(attempt.SecretDiscarded);
        Assert.Equal(0,opened);
        Assert.Equal(DBNull.Value,await Exec(owner,"SELECT consumed_at FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,attempt.PermitId));
    }

    [Fact]
    public async Task Independent_issuer_exit_loses_nonce_and_new_process_cannot_reuse_permit()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.issue_installation_bootstrap_capability(uuid,uuid,bigint,text,text,uuid,bytea),platform.consume_installation_bootstrap_capability(uuid,uuid,uuid,bigint,text,text,uuid,bytea) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length='0'; ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length_on_error='0'");
        await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)",new[] { "https://module.example" },Guid.NewGuid(),0L);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token=(long)(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_work($1)",tenant))!;
        var correlation=Guid.NewGuid();
        const string script="""
import os, secrets, hashlib, subprocess, sys
mode=os.environ['CASE_MODE']
if mode == 'issue':
    digest=hashlib.sha256(secrets.token_bytes(32)).hexdigest()
    sql="SELECT platform.issue_installation_bootstrap_capability('%s','%s',%s,'manifest','https://module.example/manifest.json','%s',decode('%s','hex'));" % (os.environ['TENANT_ID'],os.environ['WORK_ID'],os.environ['TOKEN_ID'],os.environ['CORR_ID'],digest)
else:
    sql="SELECT count(*) FROM platform.consume_installation_bootstrap_capability('%s','%s','%s',%s,'manifest','https://module.example/manifest.json','%s',decode(repeat('00',32),'hex'));" % (os.environ['TENANT_ID'],os.environ['PERMIT_ID'],os.environ['WORK_ID'],os.environ['TOKEN_ID'],os.environ['CORR_ID'])
args=['docker','exec','-i','-e','PGPASSWORD',os.environ['CONTAINER_ID'],'psql','-X','-qAt','-v','ON_ERROR_STOP=1','-h','127.0.0.1','-U',os.environ['WORKER_ROLE'],'-d',os.environ['DATABASE_NAME']]
r=subprocess.run(args,input=sql,text=True,capture_output=True,timeout=20)
if r.returncode: sys.exit(1)
print(r.stdout.strip())
""";
        async Task<string> Run(string mode,string permit="")
        {
            var start=new System.Diagnostics.ProcessStartInfo("python3") { RedirectStandardOutput=true, RedirectStandardError=true, UseShellExecute=false };
            start.ArgumentList.Add("-c"); start.ArgumentList.Add(script);
            start.Environment["CASE_MODE"]=mode; start.Environment["TENANT_ID"]=tenant.ToString(); start.Environment["WORK_ID"]=work.ToString();
            start.Environment["TOKEN_ID"]=token.ToString(System.Globalization.CultureInfo.InvariantCulture); start.Environment["CORR_ID"]=correlation.ToString();
            start.Environment["PERMIT_ID"]=permit; start.Environment["CONTAINER_ID"]=db.Container.Id; start.Environment["WORKER_ROLE"]=workerRole;
            start.Environment["DATABASE_NAME"]=db.DatabaseName; start.Environment["PGPASSWORD"]=workerPassword;
            using var process=System.Diagnostics.Process.Start(start)!;
            var output=process.StandardOutput.ReadToEndAsync(); var errors=process.StandardError.ReadToEndAsync();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(true); throw; }
            Assert.Equal(0,process.ExitCode); _=await errors;
            return (await output).Trim();
        }
        var id=Guid.Parse(await Run("issue"));
        Assert.Equal("0",await Run("restart",id.ToString()));
        Assert.Equal(DBNull.Value,await Exec(owner,"SELECT consumed_at FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,id));
    }

    [Fact]
    public async Task Bootstrap_capability_persists_only_nonce_hash_and_rejects_missing_or_wrong_secret()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.issue_installation_bootstrap_capability(uuid,uuid,bigint,text,text,uuid,bytea),platform.consume_installation_bootstrap_capability(uuid,uuid,uuid,bigint,text,text,uuid,bytea) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)",new[] { "https://module.example" },Guid.NewGuid(),0L);
        await Exec(admin, "SET log_statement='all'; SET log_parameter_max_length=0; SET log_parameter_max_length_on_error=0");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token=(long)(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_work($1)",tenant))!;
        var secret=RandomNumberGenerator.GetBytes(32); var digest=SHA256.HashData(secret); var correlation=Guid.NewGuid();
        var id=(Guid)(await Exec(admin,"SELECT platform.issue_installation_bootstrap_capability($1,$2,$3,'manifest','https://module.example/manifest.json',$4,$5)",tenant,work,token,correlation,digest))!;
        Assert.Equal(digest,(byte[])(await Exec(owner,"SELECT nonce_hash FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,id))!);
        await using (var restarted = new NpgsqlConnection(db.AdminConnectionString))
        {
            await restarted.OpenAsync();
            await Exec(restarted,"SET log_parameter_max_length=0; SET log_parameter_max_length_on_error=0");
            await Exec(restarted,$"SET ROLE {PostgresFixture.Quote(workerRole)}");
            Assert.Null(await Exec(restarted,"SELECT remaining_micros FROM platform.consume_installation_bootstrap_capability($1,$2,$3,$4,'manifest','https://module.example/manifest.json',$5,$6)",tenant,id,work,token,correlation,new byte[32]));
        }
        Assert.Equal(DBNull.Value,await Exec(owner,"SELECT consumed_at FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,id));
        Assert.NotNull(await Exec(admin,"SELECT remaining_micros FROM platform.consume_installation_bootstrap_capability($1,$2,$3,$4,'manifest','https://module.example/manifest.json',$5,$6)",tenant,id,work,token,correlation,secret));
        var (stdout,stderr)=await db.Container.GetLogsAsync();
        var logs=stdout+stderr;
        Assert.Contains("consume_installation_bootstrap_capability",logs,StringComparison.Ordinal);
        Assert.False(logs.Contains(Convert.ToHexString(secret),StringComparison.OrdinalIgnoreCase));
        Assert.False(logs.Contains(Convert.ToBase64String(secret),StringComparison.Ordinal));
        CryptographicOperations.ZeroMemory(secret);
    }

    [Fact]
    public async Task Bootstrap_connector_uses_issued_private_network_profile_not_caller_or_new_policy()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.issue_installation_bootstrap_permit(uuid,uuid,bigint,text,text,uuid),platform.consume_installation_bootstrap_with_policy(uuid,uuid,uuid,bigint,text,text,uuid) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { "https://module.example" },new[] { "10.0.0.0/8" },Guid.NewGuid(),0L);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token=(long)(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_work($1)",tenant))!;
        var uri=new Uri("https://module.example/manifest.json");
        async Task<BootstrapPermitAttempt> Issue()
        {
            var correlation=Guid.NewGuid();
            var permit=(Guid)(await Exec(admin,"SELECT platform.issue_installation_bootstrap_permit($1,$2,$3,'manifest',$4,$5)",tenant,work,token,uri.OriginalString,correlation))!;
            return new(tenant,permit,work,token,"manifest",uri.OriginalString,correlation);
        }
        var oldPolicyPermit=await Issue();
        await Exec(owner, "SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { "https://module.example" },Array.Empty<string>(),Guid.NewGuid(),1L);
        var opened=0;
        var connector=new BootstrapPermitConnector((_,_) => Task.FromResult(new[] { IPAddress.Parse("10.1.2.3") }),(_,_,_) => { opened++; return Task.FromResult<Stream>(Stream.Null); });
        await connector.ConnectAsync(uri,oldPolicyPermit,admin,default);
        Assert.Equal(1,opened);
        var newPolicyPermit=await Issue();
        var denied=await Assert.ThrowsAsync<ManifestFetchException>(() => connector.ConnectAsync(uri,newPolicyPermit,admin,default));
        Assert.Equal(FetchFailure.AddressDenied,denied.Reason);
        Assert.Equal(1,opened);
        Assert.Equal(DBNull.Value,await Exec(owner,"SELECT consumed_at FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,newPolicyPermit.PermitId));
        await Exec(owner, "SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { "https://module.example" },new[] { "10.0.0.0/8", "fc00::/7" },Guid.NewGuid(),2L);
        var mixedPermit=await Issue();
        var mixed=new BootstrapPermitConnector((_,_) => Task.FromResult(new[] { IPAddress.Parse("10.1.2.3"),IPAddress.Loopback }),(_,_,_) => { opened++; return Task.FromResult<Stream>(Stream.Null); });
        Assert.Equal(FetchFailure.AddressDenied,(await Assert.ThrowsAsync<ManifestFetchException>(() => mixed.ConnectAsync(uri,mixedPermit,admin,default))).Reason);
        foreach (var reserved in new[] { "127.0.0.1", "169.254.169.254", "fe80::1", "fd00:ec2::254" })
        {
            var reservedPermit=await Issue();
            var deniedAddress=new BootstrapPermitConnector((_,_) => Task.FromResult(new[] { IPAddress.Parse(reserved) }),(_,_,_) => { opened++; return Task.FromResult<Stream>(Stream.Null); });
            Assert.Equal(FetchFailure.AddressDenied,(await Assert.ThrowsAsync<ManifestFetchException>(() => deniedAddress.ConnectAsync(uri,reservedPermit,admin,default))).Reason);
        }
        Assert.Equal(1,opened);
        var tamperedPermit=await Issue();
        await Exec(owner,"UPDATE platform.installation_egress_policy_history SET allowed_private_networks=ARRAY[]::text[] WHERE revision=3");
        var mismatch=await Assert.ThrowsAsync<InvalidOperationException>(() => connector.ConnectAsync(uri,tamperedPermit,admin,default));
        Assert.Equal("INSTALL_PERMIT_DENIED",mismatch.Message);
        Assert.Equal(DBNull.Value,await Exec(owner,"SELECT consumed_at FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,tamperedPermit.PermitId));
    }

    [Fact]
    public async Task Policy_network_upgrade_refuses_history_without_pinned_networks()
    {
        await Exec(owner,"DELETE FROM platform.installation_work WHERE tenant_id=$1",tenant);
        await Exec(owner,"DELETE FROM platform.installations WHERE tenant_id=$1",tenant);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261128180000_InstallationBootstrapDeadline");
        await using var snapshot = new NpgsqlConnection(db.MigrationConnectionString); await snapshot.OpenAsync();
        await using var tx = await snapshot.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        Assert.Equal(0L, await Exec(snapshot, "SELECT count(*) FROM platform.installation_egress_policy_history"));
        Assert.Equal(1L, await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", new[] { "https://module.example" },Guid.NewGuid(),0L));
        var sql = migrator.GenerateScript("20261128180000_InstallationBootstrapDeadline", "20261128190000_InstallationEgressNetworks", MigrationsSqlGenerationOptions.NoTransactions);
        await using var command = new NpgsqlCommand(sql,snapshot,tx);
        var stale = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Contains("read committed", stale.MessageText);
        await tx.RollbackAsync();
        var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync());
        Assert.Contains("reviewed network migration", error.MessageText);
        Assert.Equal(1L, await Exec(owner,"SELECT count(*) FROM platform.installation_egress_policy_history"));
    }

    [Fact]
    public async Task Operator_policy_pins_only_canonical_private_cidrs_in_revision_history()
    {
        var origins = new[] { "https://module.example" };
        var networks = new[] { "10.0.0.0/8", "fd00::/8" };
        Assert.Equal(1L, await Exec(owner, "SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",origins,networks,Guid.NewGuid(),0L));
        Assert.Equal(networks, (string[])(await Exec(owner,"SELECT allowed_private_networks FROM platform.installation_egress_policy_history WHERE revision=1"))!);
        Assert.Equal(true, await Exec(owner,"SELECT profile_hash=sha256(convert_to(json_build_object('origins',allowed_origins,'privateNetworks',allowed_private_networks)::text,'UTF8')) FROM platform.installation_egress_policy_history WHERE revision=1"));
        foreach (var invalid in new[] { "0.0.0.0/0", "127.0.0.0/8", "169.254.0.0/16", "100.64.0.0/10", "10.0.0.1/8", "fc00::/6", "fe80::/10" })
            await Assert.ThrowsAsync<PostgresException>(() => Exec(owner,"SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",origins,new[] { invalid },Guid.NewGuid(),1L));
        Assert.Equal(2L, await Exec(owner,"SELECT platform.replace_installation_egress_policy($1,$2,$3)",origins,Guid.NewGuid(),1L));
        Assert.Empty((string[])(await Exec(owner,"SELECT allowed_private_networks FROM platform.installation_egress_policy_history WHERE revision=2"))!);
    }

    [Fact]
    public async Task Same_origin_schema_processes_without_separate_egress_consent()
    {
        var address=NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus==OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .First(a => a.AddressFamily==AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        using var tlsKey=RSA.Create(2048);
        var tlsRequest=new CertificateRequest("CN=module.example",tlsKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder(); names.AddDnsName("module.example"); tlsRequest.CertificateExtensions.Add(names.Build());
        using var certificate=tlsRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));
        var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(address,0,listen => listen.UseHttps(certificate)));
        await using var server=builder.Build(); var requests=0;
        server.Run(async http => { Interlocked.Increment(ref requests); await http.Response.WriteAsync("{}"); });
        await server.StartAsync();
        var origin=$"https://module.example:{new Uri(server.Urls.Single()).Port}";
        var target=origin+"/schema.json";
        var document=JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory,"../../../../Contract/fixtures/wave3-publisher/manifest.json")))!;
        document["baseUrl"]=origin;
        foreach (var schema in new[] { document["events"]![0]!["schema"]!,document["actions"]![0]!["inputSchema"]!,document["actions"]![0]!["outputSchema"]!,document["panels"]![0]!["outputSchema"]! })
        { schema["uri"]=target; schema["sha256"]=Convert.ToHexStringLower(SHA256.HashData("{}"u8.ToArray())); }
        var body=Encoding.UTF8.GetBytes(document.ToJsonString());
        using var signingKey=Key.Create(SignatureAlgorithm.Ed25519);
        var rawKey=signingKey.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        var signature=SignatureAlgorithm.Ed25519.Sign(signingKey,body);
        var sidecarBytes=JsonSerializer.SerializeToUtf8Bytes(new { algorithm="Ed25519",keyId="key-1",signature=Base64Url.EncodeToString(signature) });
        var snapshot=JsonSerializer.SerializeToUtf8Bytes(new { publishers=new[] { new { moduleId="com.example.demo",keyId="key-1",publicKey=Convert.ToBase64String(rawKey),status="active",allowedOrigins=new[] { origin } } },namespaces=new[] { new { moduleId="com.example.demo",prefix="demo." } } });
        await Exec(owner,"INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner,"UPDATE platform.installations SET manifest_url=$2 WHERE tenant_id=$1",tenant,origin+"/manifest.json");
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.claim_installation_schema_work(uuid),platform.lock_installation_actor(uuid,uuid),platform.lock_installation_trust(),platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text),platform.get_installation_schema_candidate(uuid,uuid,bigint),platform.store_installation_schemas(uuid,uuid,bigint,text,bigint,text[],text[],text[],bytea[]),platform.issue_installation_schema_permit(uuid,uuid,bigint,text,bytea,text,bigint,uuid,bytea),platform.consume_installation_schema_permit(uuid,uuid,uuid,bigint,bytea,uuid,bytea),platform.bootstrap_sensitive_logging_safe() TO {PostgresFixture.Quote(workerRole)}");
        var ranges=new[] { "10.0.0.0/8","172.16.0.0/12","192.168.0.0/16" }.Select(System.Net.IPNetwork.Parse);
        var networks=ranges.Any(range => range.Contains(address)) ? new[] { address+"/32" } : Array.Empty<string>();
        await Exec(owner,"SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { origin },networks,Guid.NewGuid(),0L);
        await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",snapshot,Guid.NewGuid(),0L);
        await Exec(admin,$"ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length='0'; ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length_on_error='0'");
        await Exec(admin,$"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token=Assert.IsType<long>(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_work($1)",tenant));
        var manifest=new FetchResult([.. body],new Uri(origin+"/manifest.json"));
        var sidecar=new FetchResult([.. sidecarBytes],new Uri(origin+"/manifest.json.sig.json"));
        await using (var tx=await admin.BeginTransactionAsync()) { Assert.True(await InstallationSignedManifestStore.StoreAsync(admin,tx,tenant,work,token,manifest,sidecar,default)); await tx.CommitAsync(); }
        Assert.Equal("fetching_schemas",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1",tenant));
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_egress_consents WHERE tenant_id=$1",tenant));
        token=Assert.IsType<long>(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_schema_work($1)",tenant));
        var connectionString=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        await using var capability=new SchemaCapabilityClient(connectionString,(_,_) => Task.FromResult(new[] { address }));
        var client=new SafeFetchClient((_,_) => Task.FromResult(new[] { address }),certificate);
        Assert.True(await InstallationSchemaProcessor.ProcessAsync(admin,capability,client,tenant,work,token,Guid.NewGuid(),default));
        Assert.Equal(1,requests);
        Assert.Equal("pending_approval",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1",tenant));
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_egress_consents WHERE tenant_id=$1",tenant));
    }
    [Fact]
    public async Task Schema_processing_commits_empty_verified_graph_without_network()
    {
        var document=JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory,"../../../../Contract/fixtures/wave3-publisher/manifest.json")))!;
        document.AsObject().Remove("events"); document.AsObject().Remove("actions"); document.AsObject().Remove("panels");
        document["capabilities"]=new JsonArray("navigation","health");
        var body=Encoding.UTF8.GetBytes(document.ToJsonString());
        using var signingKey=Key.Create(SignatureAlgorithm.Ed25519);
        var rawKey=signingKey.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        var signature=SignatureAlgorithm.Ed25519.Sign(signingKey,body);
        var sidecarBytes=JsonSerializer.SerializeToUtf8Bytes(new { algorithm="Ed25519",keyId="key-1",signature=Base64Url.EncodeToString(signature) });
        var snapshot=JsonSerializer.SerializeToUtf8Bytes(new { publishers=new[] { new { moduleId="com.example.demo",keyId="key-1",publicKey=Convert.ToBase64String(rawKey),status="active",allowedOrigins=new[] { "https://demo.example.net" } } },namespaces=Array.Empty<object>() });
        await Exec(owner,"INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner,"UPDATE platform.installations SET manifest_url='https://demo.example.net/manifest.json' WHERE tenant_id=$1",tenant);
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.claim_installation_schema_work(uuid),platform.lock_installation_actor(uuid,uuid),platform.lock_installation_trust(),platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text),platform.get_installation_schema_candidate(uuid,uuid,bigint),platform.store_installation_schemas(uuid,uuid,bigint,text,bigint,text[],text[],text[],bytea[]) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner,"SELECT platform.replace_installation_egress_policy($1,$2,$3)",new[] { "https://demo.example.net" },Guid.NewGuid(),0L);
        await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",snapshot,Guid.NewGuid(),0L);
        await Exec(admin,$"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token=Assert.IsType<long>(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_work($1)",tenant));
        var manifest=new FetchResult([.. body],new Uri("https://demo.example.net/manifest.json"));
        var sidecar=new FetchResult([.. sidecarBytes],new Uri("https://demo.example.net/manifest.json.sig.json"));
        await using (var tx=await admin.BeginTransactionAsync()) { Assert.True(await InstallationSignedManifestStore.StoreAsync(admin,tx,tenant,work,token,manifest,sidecar,default)); await tx.CommitAsync(); }
        token=Assert.IsType<long>(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_schema_work($1)",tenant));
        var connectionString=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        var attempted=false;
        await using var capability=new SchemaCapabilityClient(connectionString,(_,_) => { attempted=true; throw new InvalidOperationException(); });
        Assert.True(await InstallationSchemaProcessor.ProcessAsync(admin,capability,new SafeFetchClient(),tenant,work,token,Guid.NewGuid(),default));
        Assert.False(attempted);
        Assert.Equal("pending_approval",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1",tenant));
        Assert.Equal(true,await Exec(owner,"SELECT schemas_verified FROM platform.installation_manifest_snapshots WHERE tenant_id=$1",tenant));
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_schema_snapshots WHERE tenant_id=$1",tenant));
    }
    [Fact]
    public async Task Schema_https_fetch_sends_exact_signed_target_after_consumption_commit()
    {
        var address = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .First(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        using var tlsKey=RSA.Create(2048);
        var tlsRequest=new CertificateRequest("CN=schemas.example.net",tlsKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder(); names.AddDnsName("schemas.example.net"); tlsRequest.CertificateExtensions.Add(names.Build());
        using var certificate=tlsRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));
        var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(address,0,listen => listen.UseHttps(certificate)));
        await using var server=builder.Build();
        string? rawTarget=null; var observedCommitted=false; Guid permitId=default; var status=200; var received=0; byte[] responseBody="{}"u8.ToArray();
        server.Run(async http => {
            Interlocked.Increment(ref received);
            rawTarget=http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget;
            observedCommitted=await Exec(owner,"SELECT consumed_at IS NOT NULL FROM platform.installation_schema_permits WHERE tenant_id=$1 AND id=$2",tenant,permitId) is true;
            http.Response.StatusCode=status;
            if (status==302) http.Response.Headers.Location="https://other.example/";
            await http.Response.Body.WriteAsync(responseBody);
        });
        await server.StartAsync();
        var port=new Uri(server.Urls.Single()).Port;
        var target=$"https://schemas.example.net:{port}/a%2Fb.json?x=1&x=2";
        var origin=$"https://schemas.example.net:{port}";
        var document=JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory,"../../../../Contract/fixtures/wave3-publisher/manifest.json")))!;
        foreach (var schema in new[] { document["events"]![0]!["schema"]!, document["actions"]![0]!["inputSchema"]!, document["actions"]![0]!["outputSchema"]!, document["panels"]![0]!["outputSchema"]! })
        {
            schema["uri"]=target;
            schema["sha256"]=Convert.ToHexStringLower(SHA256.HashData("{}"u8.ToArray()));
        }
        var body=Encoding.UTF8.GetBytes(document.ToJsonString());
        using var signingKey=Key.Create(SignatureAlgorithm.Ed25519);
        var rawKey=signingKey.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        var signature=SignatureAlgorithm.Ed25519.Sign(signingKey,body);
        var sidecarBytes=JsonSerializer.SerializeToUtf8Bytes(new { algorithm="Ed25519",keyId="key-1",signature=Base64Url.EncodeToString(signature) });
        var snapshot=JsonSerializer.SerializeToUtf8Bytes(new { publishers=new[] { new { moduleId="com.example.demo",keyId="key-1",publicKey=Convert.ToBase64String(rawKey),status="active",allowedOrigins=new[] { "https://demo.example.net" } } },namespaces=new[] { new { moduleId="com.example.demo",prefix="demo." } } });
        await Exec(owner,"INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner,"UPDATE platform.installations SET manifest_url='https://demo.example.net/manifest.json' WHERE tenant_id=$1",tenant);
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.lock_installation_actor(uuid,uuid),platform.lock_installation_trust(),platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text),platform.lock_installation_consent_actors(uuid,uuid,text,text),platform.lock_installation_consent_proof(uuid,uuid),platform.store_reverified_installation_consent(uuid,uuid,text,text,bigint,text,text[],uuid,bigint),platform.get_installation_schema_candidate(uuid,uuid,bigint),platform.issue_installation_schema_permit(uuid,uuid,bigint,text,bytea,text,bigint,uuid,bytea),platform.consume_installation_schema_permit(uuid,uuid,uuid,bigint,bytea,uuid,bytea),platform.bootstrap_sensitive_logging_safe() TO {PostgresFixture.Quote(workerRole)}");
        var privateRanges=new[] { "10.0.0.0/8","172.16.0.0/12","192.168.0.0/16" }.Select(System.Net.IPNetwork.Parse);
        var networks=privateRanges.Any(range => range.Contains(address)) ? new[] { address+"/32" } : Array.Empty<string>();
        await Exec(owner,"SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { origin },networks,Guid.NewGuid(),0L);
        await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",snapshot,Guid.NewGuid(),0L);
        await Exec(admin,$"ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length='0'; ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length_on_error='0'");
        await Exec(admin,"SET log_parameter_max_length=0; SET log_parameter_max_length_on_error=0");
        await Exec(admin,$"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token=Assert.IsType<long>(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_work($1)",tenant));
        var manifest=new FetchResult([.. body],new Uri("https://demo.example.net/manifest.json"));
        var sidecar=new FetchResult([.. sidecarBytes],new Uri("https://demo.example.net/manifest.json.sig.json"));
        await using (var tx=await admin.BeginTransactionAsync()) { Assert.True(await InstallationSignedManifestStore.StoreAsync(admin,tx,tenant,work,token,manifest,sidecar,default)); await tx.CommitAsync(); }
        var installation=Assert.IsType<Guid>(await Exec(owner,"SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
        var connectionString=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        await Exec(owner,"UPDATE platform.installation_work SET state='leased',lease_until=clock_timestamp()+interval '1 minute',claim_token=claim_token+1 WHERE tenant_id=$1 AND id=$2",tenant,work);
        token=Assert.IsType<long>(await Exec(owner,"SELECT claim_token FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
        await using (var deniedCapability=new SchemaCapabilityClient(connectionString,(_,_) => Task.FromResult(new[] { address })))
        {
            var denied=await Assert.ThrowsAsync<InvalidOperationException>(() => deniedCapability.IssueAsync(tenant,work,token,target,Guid.NewGuid(),default));
            Assert.Equal("INSTALL_PERMIT_DENIED",denied.Message);
        }
        Assert.Equal(0,received);
        await Exec(owner,"UPDATE platform.installation_work SET state='pending',lease_until=NULL WHERE tenant_id=$1 AND id=$2",tenant,work);
        await using (var tx=await admin.BeginTransactionAsync()) { Assert.Equal("accepted",await InstallationEgressConsentStore.StoreAsync(admin,tx,tenant,installation,"issuer","subject",2,Convert.ToHexStringLower(SHA256.HashData(body)),[origin],Guid.NewGuid(),default)); await tx.CommitAsync(); }
        await Exec(owner,"UPDATE platform.installation_work SET state='leased',lease_until=clock_timestamp()+interval '1 minute',claim_token=claim_token+1 WHERE tenant_id=$1 AND id=$2",tenant,work);
        token=Assert.IsType<long>(await Exec(owner,"SELECT claim_token FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.get_installation_schema_correlation(uuid,uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        var originalCorrelation=Assert.IsType<Guid>(await Exec(owner,"SELECT correlation_id FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        Assert.Equal(originalCorrelation,await Exec(admin,"SELECT platform.get_installation_schema_correlation($1,$2,$3)",tenant,work,token));
        Assert.Equal(DBNull.Value,await Exec(admin,"SELECT platform.get_installation_schema_correlation($1,$2,$3)",tenant,work,token+1));
        Assert.Equal(DBNull.Value,await Exec(admin,"SELECT platform.get_installation_schema_correlation($1,$2,$3)",other,work,token));
        await using var capability=new SchemaCapabilityClient(connectionString,(_,_) => Task.FromResult(new[] { address }));
        using var attempt=await capability.IssueAsync(tenant,work,token,target,Guid.NewGuid(),default); permitId=attempt.PermitId;
        var client=new SafeFetchClient((_,_) => Task.FromResult(new[] { address }),certificate);
        var response=await client.FetchSchemaAsync(attempt,capability,default);
        Assert.Equal("{}",Encoding.UTF8.GetString(response.Bytes.AsSpan()));
        Assert.Equal("/a%2Fb.json?x=1&x=2",rawTarget);
        Assert.True(observedCommitted);
        var loaded=await InstallationSchemaProcessor.LoadAsync(admin,capability,client,tenant,work,token,Guid.NewGuid(),default);
        Assert.Single(loaded.Schemas);
        Assert.Equal("{}",Encoding.UTF8.GetString(loaded.Schemas[0].Bytes.AsSpan()));
        responseBody="{ }"u8.ToArray();
        var badHash=await Assert.ThrowsAsync<ManifestValidationException>(() => InstallationSchemaProcessor.LoadAsync(admin,capability,client,tenant,work,token,Guid.NewGuid(),default));
        Assert.Equal(ManifestFailure.SchemaHash,badHash.Reason);
        responseBody="{}"u8.ToArray();
        status=302;
        using (var redirect=await capability.IssueAsync(tenant,work,token,target,Guid.NewGuid(),default))
        {
            permitId=redirect.PermitId;
            var error=await Assert.ThrowsAsync<ManifestFetchException>(() => client.FetchSchemaAsync(redirect,capability,default));
            Assert.Equal(FetchFailure.HttpStatus,error.Reason);
        }
        status=200; responseBody=new byte[SafeFetchClient.SchemaLimit+1];
        using (var oversized=await capability.IssueAsync(tenant,work,token,target,Guid.NewGuid(),default))
        {
            permitId=oversized.PermitId;
            var error=await Assert.ThrowsAsync<ManifestFetchException>(() => client.FetchSchemaAsync(oversized,capability,default));
            Assert.Equal(FetchFailure.TooLarge,error.Reason);
        }
        using var wrongKey=RSA.Create(2048);
        var wrongRequest=new CertificateRequest("CN=wrong.example",wrongKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var wrongRoot=wrongRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));
        var untrusted=new SafeFetchClient((_,_) => Task.FromResult(new[] { address }),wrongRoot);
        using (var wrongTls=await capability.IssueAsync(tenant,work,token,target,Guid.NewGuid(),default))
        {
            var error=await Assert.ThrowsAsync<ManifestFetchException>(() => untrusted.FetchSchemaAsync(wrongTls,capability,default));
            Assert.Equal(FetchFailure.Transport,error.Reason);
        }
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.store_installation_schemas(uuid,uuid,bigint,text,bigint,text[],text[],text[],bytea[]) TO {PostgresFixture.Quote(workerRole)}");
        var revokedSnapshot=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(snapshot).Replace("\"active\"","\"revoked\"",StringComparison.Ordinal));
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.True(await InstallationSchemaSnapshotStore.StoreAsync(admin,tx,tenant,work,token,loaded,default));
            var revoke=Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",revokedSnapshot,Guid.NewGuid(),1L);
            Assert.NotSame(revoke,await Task.WhenAny(revoke,Task.Delay(250)));
            await tx.RollbackAsync();
            Assert.Equal(2L,await revoke.WaitAsync(TimeSpan.FromSeconds(4)));
        }
        await using (var tx=await admin.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<PublisherVerificationException>(() => InstallationSchemaSnapshotStore.StoreAsync(admin,tx,tenant,work,token,loaded,default));
            await tx.RollbackAsync();
        }
        await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",snapshot,Guid.NewGuid(),2L);
        await Exec(owner,"SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",Array.Empty<string>(),networks,Guid.NewGuid(),1L);
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.False(await InstallationSchemaSnapshotStore.StoreAsync(admin,tx,tenant,work,token,loaded,default));
            await tx.RollbackAsync();
        }
        await Exec(owner,"SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { origin },networks,Guid.NewGuid(),2L);
        await Exec(owner,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.False(await InstallationSchemaSnapshotStore.StoreAsync(admin,tx,tenant,work,token,loaded,default));
            await tx.RollbackAsync();
        }
        await Exec(owner,"UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
        var tampered=loaded with { Schemas=[loaded.Schemas[0] with { Bytes=[1] }] };
        await using (var tx=await admin.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => InstallationSchemaSnapshotStore.StoreAsync(admin,tx,tenant,work,token,tampered,default));
            await tx.RollbackAsync();
        }
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.False(await InstallationSchemaSnapshotStore.StoreAsync(admin,tx,tenant,work,token+1,loaded,default));
            Assert.True(await InstallationSchemaSnapshotStore.StoreAsync(admin,tx,tenant,work,token,loaded,default));
            await tx.RollbackAsync();
        }
        Assert.Equal("fetching_schemas",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        responseBody="{}"u8.ToArray();
        await Exec(owner,"CREATE FUNCTION platform.test_schema_commit_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected'; END $$");
        await Exec(owner,"CREATE CONSTRAINT TRIGGER test_schema_commit_failure AFTER INSERT ON platform.installation_schema_snapshots DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION platform.test_schema_commit_failure()");
        var correlation=Guid.NewGuid();
        var unknown=await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationSchemaProcessor.ProcessAsync(admin,capability,client,tenant,work,token,correlation,default));
        Assert.Equal("INSTALL_COMMIT_UNKNOWN",unknown.Reason); Assert.Equal(correlation,unknown.CorrelationId);
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_schema_snapshots WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
        Assert.Equal("fetching_schemas",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        await Exec(owner,"DROP TRIGGER test_schema_commit_failure ON platform.installation_schema_snapshots");
        await Exec(owner,"DROP FUNCTION platform.test_schema_commit_failure()");
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.list_installation_work_tenants(uuid,integer),platform.expire_installation_work(uuid),platform.claim_installation_schema_work(uuid),platform.heartbeat_installation_schema_work(uuid,uuid,bigint),platform.fail_installation_schema_work(uuid,uuid,bigint,text),platform.expire_installation_schema_work(uuid) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner,"UPDATE platform.installation_work SET state='pending',lease_until=NULL,next_attempt_at=clock_timestamp() WHERE tenant_id=$1 AND id=$2",tenant,work);
        await using var scanSource=NpgsqlDataSource.Create(connectionString);
        var log=new WorkerLog();
        await using var bootstrapCapability=new BootstrapCapabilityClient(connectionString,(_,_) => Task.FromResult(new[] { address }));
        var pump=new InstallationWorkerPump((cursor,ct) => InstallationWorkerCycle.RunPageAsync(scanSource,cursor,100,bootstrapCapability,client,log,ct),
            (cursor,ct) => InstallationSchemaWorkerCycle.RunPageAsync(scanSource,cursor,100,capability,client,log,ct,TimeSpan.FromMilliseconds(50),() => throw new IOException("simulated lost acknowledgement")),log);
        await pump.RunOnceAsync(default);
        Assert.Contains(log.Messages,message => message.Contains("INSTALL_COMMIT_UNKNOWN",StringComparison.Ordinal) && message.Contains(originalCorrelation.ToString(),StringComparison.Ordinal));
        Assert.DoesNotContain(log.Messages,message => message.Contains(target,StringComparison.Ordinal));
        Assert.Equal("pending_approval",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.installation_schema_snapshots WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.lock_installation_approval_proof(uuid,uuid,text,text) TO {PostgresFixture.Quote(workerRole)}");
        async Task<object?> ApprovalProof(Guid selected,string approver) => await Exec(admin,"SELECT manifest_hash FROM platform.lock_installation_approval_proof($1,$2,$3,$4)",selected,installation,"issuer",approver);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(body)),await ApprovalProof(tenant,"subject"));
        await using (var tx=await admin.BeginTransactionAsync())
        {
            var proof=await InstallationApprovalProofReader.ReadAsync(admin,tx,tenant,installation,"issuer","subject",default);
            Assert.NotNull(proof); Assert.Single(proof.Schemas);
            Assert.Equal(target,proof.Schemas[0].Reference.Uri.OriginalString);
            await tx.RollbackAsync();
        }
        await Exec(owner,"UPDATE platform.installation_schema_snapshots SET bytes=convert_to('{ }','UTF8'),sha256=encode(sha256(convert_to('{ }','UTF8')),'hex') WHERE tenant_id=$1 AND installation_id=$2",tenant,installation);
        await using (var tx=await admin.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => InstallationApprovalProofReader.ReadAsync(admin,tx,tenant,installation,"issuer","subject",default));
            await tx.RollbackAsync();
        }
        await Exec(owner,"UPDATE platform.installation_schema_snapshots SET bytes=convert_to('{}','UTF8'),sha256=encode(sha256(convert_to('{}','UTF8')),'hex') WHERE tenant_id=$1 AND installation_id=$2",tenant,installation);
        await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",revokedSnapshot,Guid.NewGuid(),3L);
        await using (var tx=await admin.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<PublisherVerificationException>(() => InstallationApprovalProofReader.ReadAsync(admin,tx,tenant,installation,"issuer","subject",default));
            await tx.RollbackAsync();
        }
        await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",snapshot,Guid.NewGuid(),4L);
        Assert.Null(await ApprovalProof(other,"subject"));
        Assert.Null(await ApprovalProof(tenant,"unknown"));
        await Exec(owner,"UPDATE platform.installation_egress_consents SET approved_origins=ARRAY['https://wrong.example'] WHERE tenant_id=$1",tenant);
        Assert.Null(await ApprovalProof(tenant,"subject"));
        await Exec(owner,"UPDATE platform.installation_egress_consents SET approved_origins=$2 WHERE tenant_id=$1",tenant,new[] { origin });
        await Exec(owner,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
        Assert.Null(await ApprovalProof(tenant,"subject"));
        await Exec(owner,"UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.NotNull(await ApprovalProof(tenant,"subject"));
            var change=Exec(owner,"SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",Array.Empty<string>(),networks,Guid.NewGuid(),3L);
            Assert.NotSame(change,await Task.WhenAny(change,Task.Delay(250)));
            await tx.RollbackAsync();
            Assert.Equal(4L,await change.WaitAsync(TimeSpan.FromSeconds(4)));
        }
        await using (var proofApp=new NpgsqlConnection(db.ApplicationConnectionString))
        {
            await proofApp.OpenAsync();
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,(await Assert.ThrowsAsync<PostgresException>(() => Exec(proofApp,"SELECT * FROM platform.lock_installation_approval_proof($1,$2,$3,$4)",tenant,installation,"issuer","subject"))).SqlState);
        }
        await Exec(owner,"SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { origin },networks,Guid.NewGuid(),4L);
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.store_installation_approval(uuid,uuid,text,text,bigint,text,text[],text[],text[],uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        var approvalRevision=Assert.IsType<long>(await Exec(owner,"SELECT revision FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        var manifestHash=Convert.ToHexStringLower(SHA256.HashData(body));
        var schemaHashes=new[] { Convert.ToHexStringLower(SHA256.HashData("{}"u8.ToArray())) };
        async Task<string> Approve(NpgsqlTransaction tx,long revision,string hash,string[] hashes,string[] scopes,string[] origins) =>
            await InstallationApprovalStore.ApproveAsync(admin,tx,tenant,installation,"issuer","subject",revision,hash,hashes,scopes,origins,Guid.NewGuid(),default);
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.Equal("stale",await Approve(tx,approvalRevision-1,manifestHash,schemaHashes,["demo.events.publish"],[origin]));
            Assert.Equal("conflict",await Approve(tx,approvalRevision,new string('a',64),schemaHashes,["demo.events.publish"],[origin]));
            Assert.Equal("conflict",await Approve(tx,approvalRevision,manifestHash,[new string('a',64)],["demo.events.publish"],[origin]));
            Assert.Equal("conflict",await Approve(tx,approvalRevision,manifestHash,schemaHashes,["unrequested.scope"],[origin]));
            Assert.Equal("conflict",await Approve(tx,approvalRevision,manifestHash,schemaHashes,["demo.events.publish"],[]));
            Assert.Equal("accepted",await Approve(tx,approvalRevision,manifestHash,schemaHashes,["demo.events.publish"],[origin]));
            await tx.RollbackAsync();
        }
        Assert.Equal("pending_approval",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.approved'",tenant));
        await Exec(owner,"CREATE FUNCTION platform.test_approval_audit_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.action='installation.approved' THEN RAISE EXCEPTION 'injected'; END IF; RETURN NEW; END $$");
        await Exec(owner,"CREATE CONSTRAINT TRIGGER test_approval_audit_failure AFTER INSERT ON audit.entries DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION platform.test_approval_audit_failure()");
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.Equal("accepted",await Approve(tx,approvalRevision,manifestHash,schemaHashes,["demo.events.publish"],[origin]));
            await Assert.ThrowsAsync<PostgresException>(() => tx.CommitAsync());
        }
        Assert.Equal("pending_approval",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_approvals WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
        await Exec(owner,"DROP TRIGGER test_approval_audit_failure ON audit.entries");
        await Exec(owner,"DROP FUNCTION platform.test_approval_audit_failure()");
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.Equal("accepted",await Approve(tx,approvalRevision,manifestHash,schemaHashes,["demo.events.publish"],[origin]));
            await using var contenderConnection=await scanSource.OpenConnectionAsync();
            await using var contenderTransaction=await contenderConnection.BeginTransactionAsync();
            var contender=InstallationApprovalStore.ApproveAsync(contenderConnection,contenderTransaction,tenant,installation,"issuer","subject",approvalRevision,manifestHash,schemaHashes,["demo.events.publish"],[origin],Guid.NewGuid(),default);
            Assert.NotSame(contender,await Task.WhenAny(contender,Task.Delay(250)));
            await tx.CommitAsync();
            Assert.Equal("not_found",await contender.WaitAsync(TimeSpan.FromSeconds(4)));
            await contenderTransaction.RollbackAsync();
        }
        Assert.Equal("activating",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.approved'",tenant));
        Assert.Equal(approvalRevision,await Exec(owner,"SELECT active_approval_revision FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.lock_installation_activation_proof(uuid,uuid,text,text) TO {PostgresFixture.Quote(workerRole)}");
        async Task<object?> ActivationProof(Guid selected,string actor) => await Exec(admin,"SELECT manifest_hash FROM platform.lock_installation_activation_proof($1,$2,$3,$4)",selected,installation,"issuer",actor);
        Assert.Equal(manifestHash,await ActivationProof(tenant,"subject"));
        Assert.Null(await ActivationProof(other,"subject")); Assert.Null(await ActivationProof(tenant,"unknown"));
        await Exec(owner,"UPDATE platform.installations SET revision=revision+1 WHERE tenant_id=$1 AND id=$2",tenant,installation);
        Assert.Equal(manifestHash,await ActivationProof(tenant,"subject"));
        await Exec(owner,"UPDATE platform.installations SET active_approval_revision=NULL WHERE tenant_id=$1 AND id=$2",tenant,installation);
        Assert.Null(await ActivationProof(tenant,"subject"));
        await Exec(owner,"UPDATE platform.installations SET active_approval_revision=$3 WHERE tenant_id=$1 AND id=$2",tenant,installation,approvalRevision);
        await Exec(owner,"UPDATE platform.installation_manifest_snapshots SET manifest_hash=repeat('b',64) WHERE tenant_id=$1 AND installation_id=$2",tenant,installation);
        Assert.Null(await ActivationProof(tenant,"subject"));
        await Exec(owner,"UPDATE platform.installation_manifest_snapshots SET manifest_hash=$3 WHERE tenant_id=$1 AND installation_id=$2",tenant,installation,manifestHash);
        await Exec(owner,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
        Assert.Null(await ActivationProof(tenant,"subject"));
        await Exec(owner,"UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.get_installation_activation_approval(uuid,uuid,text,text) TO {PostgresFixture.Quote(workerRole)}");
        await using (var tx=await admin.BeginTransactionAsync())
        {
            var proof=await InstallationActivationProofReader.ReadAsync(admin,tx,tenant,installation,"issuer","subject",default);
            Assert.NotNull(proof); Assert.Equal(approvalRevision,proof.ApprovalRevision);
            Assert.Equal(new[] { "demo.events.publish" },proof.GrantedScopes);
            await tx.RollbackAsync();
        }
        await Exec(owner,"UPDATE platform.installation_approvals SET approved_origins=ARRAY[]::text[] WHERE tenant_id=$1 AND installation_id=$2",tenant,installation);
        await using (var tx=await admin.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => InstallationActivationProofReader.ReadAsync(admin,tx,tenant,installation,"issuer","subject",default));
            await tx.RollbackAsync();
        }
        await Exec(owner,"UPDATE platform.installation_approvals SET approved_origins=$3 WHERE tenant_id=$1 AND installation_id=$2",tenant,installation,new[] { origin });
        await Exec(owner,"SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",Array.Empty<string>(),networks,Guid.NewGuid(),5L);
        await using (var tx=await admin.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => InstallationActivationProofReader.ReadAsync(admin,tx,tenant,installation,"issuer","subject",default));
            await tx.RollbackAsync();
        }
        await Exec(owner,"SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { "https://demo.example.net",origin },networks,Guid.NewGuid(),6L);
        await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",revokedSnapshot,Guid.NewGuid(),5L);
        await using (var tx=await admin.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<PublisherVerificationException>(() => InstallationActivationProofReader.ReadAsync(admin,tx,tenant,installation,"issuer","subject",default));
            await tx.RollbackAsync();
        }
        await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",snapshot,Guid.NewGuid(),6L);
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.claim_installation_activation_work(uuid),platform.heartbeat_installation_activation_work(uuid,uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        Assert.Null(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_activation_work($1)",other));
        var activationToken=Assert.IsType<long>(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_activation_work($1)",tenant));
        Assert.Null(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_activation_work($1)",tenant));
        Assert.Equal(false,await Exec(admin,"SELECT platform.heartbeat_installation_activation_work($1,$2,$3)",tenant,work,activationToken+1));
        Assert.Equal(true,await Exec(admin,"SELECT platform.heartbeat_installation_activation_work($1,$2,$3)",tenant,work,activationToken));
        await Exec(owner,"UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",tenant,work);
        Assert.Equal(false,await Exec(admin,"SELECT platform.heartbeat_installation_activation_work($1,$2,$3)",tenant,work,activationToken));
        var replacement=Assert.IsType<long>(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_activation_work($1)",tenant));
        Assert.True(replacement>activationToken);
        await Exec(owner,"UPDATE platform.installation_approvals SET approved_at=clock_timestamp()-interval '25 hours' WHERE tenant_id=$1 AND installation_id=$2",tenant,installation);
        Assert.Equal(false,await Exec(admin,"SELECT platform.heartbeat_installation_activation_work($1,$2,$3)",tenant,work,replacement));
        await using (var expiredApproval=await admin.BeginTransactionAsync())
        {
            Assert.Null(await InstallationActivationProofReader.ReadAsync(admin,expiredApproval,tenant,installation,"issuer","subject",default));
            await expiredApproval.RollbackAsync();
        }
        await Exec(owner,"UPDATE platform.installation_approvals SET approved_at=clock_timestamp() WHERE tenant_id=$1 AND installation_id=$2",tenant,installation);
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.issue_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea),platform.consume_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea) TO {PostgresFixture.Quote(workerRole)}");
        Assert.Equal(false,await Exec(admin,"SELECT platform.issue_installation_challenge($1,$2,$3,$4,'issuer','subject',$5,$6,$7,$8,$9)",tenant,installation,work,replacement,approvalRevision,7L,Guid.NewGuid(),Guid.NewGuid(),SHA256.HashData(RandomNumberGenerator.GetBytes(32))));
        // This primitive test seeds metadata only; the separate real-Vault tests
        // establish provider creation before a production caller may issue.
        var challengeIntent=await InstallationCredentialIntentStore.PrepareAsync(owner,tenant,installation,work,replacement,"issuer","subject",Guid.NewGuid(),default);
        Assert.NotNull(challengeIntent);
        Assert.True(await InstallationCredentialIntentStore.BeginWriteAsync(owner,tenant,installation,work,replacement,"issuer","subject",challengeIntent,default,providerPin:new string('a',64)));
        Assert.Equal(true,await Exec(owner,"SELECT platform.finish_installation_credential_write($1,$2,$3,1)",tenant,challengeIntent.OperationId,replacement));
        Assert.True(await InstallationCredentialDelivery.ConfirmAsync(owner,tenant,installation,work,replacement,"issuer","subject",challengeIntent.OperationId,challengeIntent.GenerationId,1,Guid.NewGuid(),default));
        var challenge=Guid.NewGuid(); var generation=challengeIntent.GenerationId; var nonceHash=SHA256.HashData(RandomNumberGenerator.GetBytes(32));
        async Task<object?> IssueChallenge() => await Exec(admin,"SELECT platform.issue_installation_challenge($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)",tenant,installation,work,replacement,"issuer","subject",approvalRevision,7L,generation,challenge,nonceHash);
        async Task<object?> ConsumeChallenge(long claim) => await Exec(admin,"SELECT platform.consume_installation_challenge($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)",tenant,installation,work,claim,"issuer","subject",approvalRevision,7L,generation,challenge,nonceHash);
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.Equal(true,await IssueChallenge());
            Assert.Equal(false,await ConsumeChallenge(replacement+1));
            Assert.Equal(true,await ConsumeChallenge(replacement));
            Assert.Equal(false,await ConsumeChallenge(replacement));
            await tx.RollbackAsync();
        }
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_challenges WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
        Assert.Equal(true,await IssueChallenge());
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.Equal(true,await ConsumeChallenge(replacement));
            await using var otherConnection=await scanSource.OpenConnectionAsync();
            await using var otherTx=await otherConnection.BeginTransactionAsync();
            var duplicateConsume=Exec(otherConnection,"SELECT platform.consume_installation_challenge($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)",tenant,installation,work,replacement,"issuer","subject",approvalRevision,7L,generation,challenge,nonceHash);
            Assert.NotSame(duplicateConsume,await Task.WhenAny(duplicateConsume,Task.Delay(250)));
            await tx.CommitAsync();
            Assert.Equal(false,await duplicateConsume.WaitAsync(TimeSpan.FromSeconds(4)));
            await otherTx.RollbackAsync();
        }
        var expiredId=Guid.NewGuid(); var expiredNonce=SHA256.HashData(RandomNumberGenerator.GetBytes(32));
        Assert.Equal(true,await Exec(admin,"SELECT platform.issue_installation_challenge($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)",tenant,installation,work,replacement,"issuer","subject",approvalRevision,7L,generation,expiredId,expiredNonce));
        await Exec(owner,"UPDATE platform.installation_challenges SET issued_at=t.n-interval '130 seconds',expires_at=t.n-interval '10 seconds' FROM (SELECT clock_timestamp() AS n) t WHERE tenant_id=$1 AND id=$2",tenant,expiredId);
        Assert.Equal(false,await Exec(admin,"SELECT platform.consume_installation_challenge($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)",tenant,installation,work,replacement,"issuer","subject",approvalRevision,7L,generation,expiredId,expiredNonce));
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.get_installation_challenge(uuid,uuid,uuid,bigint,text,text,uuid) TO {PostgresFixture.Quote(workerRole)}");
        var freshId=Guid.NewGuid(); var freshNonce=SHA256.HashData(RandomNumberGenerator.GetBytes(32));
        Assert.Equal(true,await Exec(admin,"SELECT platform.issue_installation_challenge($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)",tenant,installation,work,replacement,"issuer","subject",approvalRevision,7L,generation,freshId,freshNonce));
        Assert.Equal(freshNonce,await Exec(admin,"SELECT nonce_hash FROM platform.get_installation_challenge($1,$2,$3,$4,$5,$6,$7)",tenant,installation,work,replacement,"issuer","subject",freshId));
        Assert.Null(await Exec(admin,"SELECT nonce_hash FROM platform.get_installation_challenge($1,$2,$3,$4,$5,$6,$7)",tenant,installation,work,replacement+1,"issuer","subject",freshId));
        Assert.Null(await Exec(admin,"SELECT nonce_hash FROM platform.get_installation_challenge($1,$2,$3,$4,$5,$6,$7)",tenant,installation,work,replacement,"issuer","subject",expiredId));
        var issued=await InstallationChallengeIssuer.IssueAsync(admin,tenant,installation,work,replacement,"issuer","subject",generation,CancellationToken.None);
        Assert.NotNull(issued);
        Assert.DoesNotContain(issued.Nonce,issued.ToString());
        var decoded=Base64Url.DecodeFromChars(issued.Nonce);
        Assert.Equal(SHA256.HashData(decoded),await Exec(admin,"SELECT nonce_hash FROM platform.get_installation_challenge($1,$2,$3,$4,$5,$6,$7)",tenant,installation,work,replacement,"issuer","subject",issued.ChallengeId));
        Assert.True(issued.ExpiresAt>issued.IssuedAt);
        Assert.Null(await InstallationChallengeIssuer.IssueAsync(admin,tenant,installation,work,replacement+1,"issuer","subject",generation,CancellationToken.None));
        var priorChallenges=await Exec(owner,"SELECT count(*) FROM platform.installation_challenges WHERE tenant_id=$1 AND installation_id=$2",tenant,installation);
        await Exec(owner,"CREATE FUNCTION platform.test_challenge_commit_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected'; END $$");
        await Exec(owner,"CREATE CONSTRAINT TRIGGER test_challenge_commit_failure AFTER INSERT ON platform.installation_challenges DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION platform.test_challenge_commit_failure()");
        var challengeCommitError=await Assert.ThrowsAsync<InvalidOperationException>(() => InstallationChallengeIssuer.IssueAsync(admin,tenant,installation,work,replacement,"issuer","subject",generation,CancellationToken.None));
        Assert.Equal("INSTALL_COMMIT_UNKNOWN",challengeCommitError.Message);
        Assert.Equal(priorChallenges,await Exec(owner,"SELECT count(*) FROM platform.installation_challenges WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
        await Exec(owner,"DROP TRIGGER test_challenge_commit_failure ON platform.installation_challenges");
        await Exec(owner,"DROP FUNCTION platform.test_challenge_commit_failure()");
        var key=RandomNumberGenerator.GetBytes(32);
        var source=$"/modules/{issued.ModuleId}/installations/{installation:D}";
        var frame=$"crm-install-challenge-v1\nPOST\n/.well-known/crm-installation-challenge\n{issued.ChallengeId:D}\n{installation:D}\n{issued.ManifestHash}\n{source}\n{issued.Nonce}\n{issued.ExpiresAt}\n";
        var challengeResponse=new JsonObject { ["challengeId"]=issued.ChallengeId.ToString("D"),["installationId"]=installation.ToString("D"),["manifestHash"]=issued.ManifestHash,
            ["source"]=source,["nonce"]=issued.Nonce,["expiresAt"]=issued.ExpiresAt,["signature"]=Base64Url.EncodeToString(HMACSHA256.HashData(key,Encoding.ASCII.GetBytes(frame))) };
        var responseBytes=Encoding.UTF8.GetBytes(challengeResponse.ToJsonString());
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.False(await InstallationChallengeConsumer.VerifyAndConsumeAsync(admin,tx,other,installation,work,replacement,"issuer","subject",generation,issued,responseBytes,key,CancellationToken.None));
            Assert.False(await InstallationChallengeConsumer.VerifyAndConsumeAsync(admin,tx,tenant,installation,work,replacement+1,"issuer","subject",generation,issued,responseBytes,key,CancellationToken.None));
            Assert.False(await InstallationChallengeConsumer.VerifyAndConsumeAsync(admin,tx,tenant,installation,work,replacement,"issuer","subject",generation,issued with { Nonce=Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)) },responseBytes,key,CancellationToken.None));
            Assert.False(await InstallationChallengeConsumer.VerifyAndConsumeAsync(admin,tx,tenant,installation,work,replacement,"issuer","subject",Guid.NewGuid(),issued,responseBytes,key,CancellationToken.None));
            Assert.False(await InstallationChallengeConsumer.VerifyAndConsumeAsync(admin,tx,tenant,installation,work,replacement,"issuer","subject",generation,issued,responseBytes,new byte[32],CancellationToken.None));
            Assert.True(await InstallationChallengeConsumer.VerifyAndConsumeAsync(admin,tx,tenant,installation,work,replacement,"issuer","subject",generation,issued,responseBytes,key,CancellationToken.None));
            await tx.RollbackAsync();
        }
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.True(await InstallationChallengeConsumer.VerifyAndConsumeAsync(admin,tx,tenant,installation,work,replacement,"issuer","subject",generation,issued,responseBytes,key,CancellationToken.None));
            await using var competingConnection=await scanSource.OpenConnectionAsync();
            await using var competingTransaction=await competingConnection.BeginTransactionAsync();
            var competing=InstallationChallengeConsumer.VerifyAndConsumeAsync(competingConnection,competingTransaction,tenant,installation,work,replacement,"issuer","subject",generation,issued,responseBytes,key,CancellationToken.None);
            Assert.NotSame(competing,await Task.WhenAny(competing,Task.Delay(250)));
            await tx.CommitAsync();
            Assert.False(await competing.WaitAsync(TimeSpan.FromSeconds(4)));
            await competingTransaction.RollbackAsync();
        }
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.False(await InstallationChallengeConsumer.VerifyAndConsumeAsync(admin,tx,tenant,installation,work,replacement,"issuer","subject",generation,issued,responseBytes,key,CancellationToken.None));
            await tx.RollbackAsync();
        }
        var beforeRevocation=await InstallationChallengeIssuer.IssueAsync(admin,tenant,installation,work,replacement,"issuer","subject",generation,CancellationToken.None);
        Assert.NotNull(beforeRevocation);
        Assert.Equal(8L,await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",revokedSnapshot,Guid.NewGuid(),7L));
        await using (var tx=await admin.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<PublisherVerificationException>(() => InstallationChallengeConsumer.VerifyAndConsumeAsync(admin,tx,tenant,installation,work,replacement,"issuer","subject",generation,beforeRevocation,responseBytes,key,CancellationToken.None));
            await tx.RollbackAsync();
        }
        Assert.Equal(9L,await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",snapshot,Guid.NewGuid(),8L));
        await using (var tx=await admin.BeginTransactionAsync())
        {
            Assert.False(await InstallationChallengeConsumer.VerifyAndConsumeAsync(admin,tx,tenant,installation,work,replacement,"issuer","subject",generation,beforeRevocation,responseBytes,key,CancellationToken.None));
            await tx.RollbackAsync();
        }
        var blocked=await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128310000_InstallationSchemaPermitConsumption"));
        Assert.Contains("forward fix",blocked.MessageText);
        Assert.Equal(true,await Exec(owner,"SELECT to_regprocedure('platform.get_installation_schema_summary(uuid,uuid)') IS NOT NULL"));
        Assert.Equal(true,await Exec(owner,"SELECT to_regprocedure('platform.get_installation_schema_correlation(uuid,uuid,bigint)') IS NOT NULL"));
        // EF rolls back migrations individually before a later guarded downgrade fails.
        // Restore the latest schema before checking current application-role readiness.
        await context.Database.MigrateAsync();
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",other.ToString());
        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_schema_snapshots"));
        await Exec(owner,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        await DatabaseRoleGrants.ApplyAsync(owner,db.ApplicationRole,default);
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,(await Assert.ThrowsAsync<PostgresException>(() => Exec(app,"SELECT count(*) FROM platform.installation_schema_snapshots"))).SqlState);
        await Exec(owner,$"GRANT SELECT ON platform.installation_schema_snapshots TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }
    [Fact]
    public async Task Capability_https_fetch_reaches_server_only_after_permit_commit()
    {
        var address = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .First(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=module.example",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder(); names.AddDnsName("module.example"); request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));
        var builder = WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(address,0,listen => listen.UseHttps(certificate)));
        await using var server = builder.Build();
        var observedCommitted = false; var received = 0; Guid permitId = default;
        var body = "fixture"u8.ToArray(); string? rawTarget = null;
        server.Run(async http => {
            Interlocked.Increment(ref received);
            rawTarget = http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget;
            observedCommitted = await Exec(owner,"SELECT consumed_at IS NOT NULL FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,permitId) is true;
            await http.Response.Body.WriteAsync(body);
        });
        await server.StartAsync();
        var uri = new Uri(new UriBuilder(server.Urls.Single()) { Host="module.example", Path="/manifest.json" }.Uri.AbsoluteUri);
        var origin = uri.GetLeftPart(UriPartial.Authority);
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, "UPDATE platform.installations SET manifest_url=$2 WHERE tenant_id=$1",tenant,uri.OriginalString);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.bootstrap_sensitive_logging_safe(),platform.issue_installation_bootstrap_capability(uuid,uuid,bigint,text,text,uuid,bytea),platform.consume_installation_bootstrap_capability(uuid,uuid,uuid,bigint,text,text,uuid,bytea) TO {PostgresFixture.Quote(workerRole)}");
        var privateRanges = new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" }.Select(System.Net.IPNetwork.Parse);
        var operatorNetworks = privateRanges.Any(range => range.Contains(address)) ? new[] { address + "/32" } : Array.Empty<string>();
        await Exec(owner, "SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { origin },operatorNetworks,Guid.NewGuid(),0L);
        await Exec(admin, $"ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length='0'; ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length_on_error='0'");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_work($1)",tenant))!;
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        await using var capability = new BootstrapCapabilityClient(connectionString,(_,_) => Task.FromResult(new[] { address }));
        var attempt = await capability.IssueAsync(tenant,work,token,"manifest",uri.OriginalString,Guid.NewGuid(),default);
        permitId=attempt.PermitId;
        var client = new SafeFetchClient((_,_) => Task.FromResult(new[] { address }),certificate);
        var response = await client.FetchBootstrapAsync(1024,attempt,capability,default);
        Assert.Equal("fixture",Encoding.UTF8.GetString(response.Bytes.AsSpan()));
        Assert.True(observedCommitted);
        Assert.Equal(1, received);
        using var wrongKey = RSA.Create(2048);
        var wrongRequest = new CertificateRequest("CN=wrong.example",wrongKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var wrongRoot = wrongRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));
        var badAttempt = await capability.IssueAsync(tenant,work,token,"manifest",uri.OriginalString,Guid.NewGuid(),default);
        var untrusted = new SafeFetchClient((_,_) => Task.FromResult(new[] { address }),wrongRoot);
        var failure = await Assert.ThrowsAsync<ManifestFetchException>(() => untrusted.FetchBootstrapAsync(1024,badAttempt,capability,default));
        Assert.Equal(FetchFailure.Transport, failure.Reason);
        Assert.Equal(1, received);
        Assert.Equal(true, await Exec(owner,"SELECT consumed_at IS NOT NULL FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,badAttempt.PermitId));
        foreach (var path in new[] { "/", "/%7e/%2F" })
        {
            var source = origin + path;
            await Exec(owner,"UPDATE platform.installations SET manifest_url=$2 WHERE tenant_id=$1",tenant,source);
            var sidecar = await capability.IssueAsync(tenant,work,token,"sidecar",source + ".sig.json",Guid.NewGuid(),default);
            permitId = sidecar.PermitId;
            body = new byte[4096];
            Assert.Equal(4096, (await client.FetchBootstrapAsync(4096,sidecar,capability,default)).Bytes.Length);
            Assert.Equal(path + ".sig.json",rawTarget);
            Assert.True(observedCommitted);
            var oversized = await capability.IssueAsync(tenant,work,token,"sidecar",source + ".sig.json",Guid.NewGuid(),default);
            permitId = oversized.PermitId;
            body = new byte[4097];
            var limit = await Assert.ThrowsAsync<ManifestFetchException>(() => client.FetchBootstrapAsync(4096,oversized,capability,default));
            Assert.Equal(FetchFailure.TooLarge,limit.Reason);
        }
        var wrongHostOrigin = origin.Replace("module.example","wrong.example",StringComparison.Ordinal);
        await Exec(owner,"SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { wrongHostOrigin },operatorNetworks,Guid.NewGuid(),1L);
        var wrongHost = wrongHostOrigin + "/manifest.json";
        await Exec(owner,"UPDATE platform.installations SET manifest_url=$2 WHERE tenant_id=$1",tenant,wrongHost);
        var mismatch = await capability.IssueAsync(tenant,work,token,"manifest",wrongHost,Guid.NewGuid(),default);
        permitId = mismatch.PermitId;
        var beforeMismatch = received;
        var hostnameFailure = await Assert.ThrowsAsync<ManifestFetchException>(() => client.FetchBootstrapAsync(1024,mismatch,capability,default));
        Assert.Equal(FetchFailure.Transport,hostnameFailure.Reason);
        Assert.Equal(beforeMismatch,received);
    }

    [Fact]
    public async Task Bootstrap_https_fetch_reaches_server_only_after_permit_commit()
    {
        var address = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .First(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=module.example",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder(); names.AddDnsName("module.example"); request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));
        var builder = WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(address,0,listen => listen.UseHttps(certificate)));
        await using var server = builder.Build();
        var observedCommitted = false; var received = 0; Guid permitId = default;
        server.Run(async http => {
            Interlocked.Increment(ref received);
            observedCommitted = await Exec(owner,"SELECT consumed_at IS NOT NULL FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,permitId) is true;
            await http.Response.Body.WriteAsync("fixture"u8.ToArray());
        });
        await server.StartAsync();
        var uri = new Uri(new UriBuilder(server.Urls.Single()) { Host="module.example", Path="/manifest.json" }.Uri.AbsoluteUri);
        var origin = uri.GetLeftPart(UriPartial.Authority);
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, "UPDATE platform.installations SET manifest_url=$2 WHERE tenant_id=$1",tenant,uri.OriginalString);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.issue_installation_bootstrap_permit(uuid,uuid,bigint,text,text,uuid),platform.consume_installation_bootstrap_with_policy(uuid,uuid,uuid,bigint,text,text,uuid) TO {PostgresFixture.Quote(workerRole)}");
        var privateRanges = new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" }.Select(System.Net.IPNetwork.Parse);
        var operatorNetworks = privateRanges.Any(range => range.Contains(address)) ? new[] { address + "/32" } : Array.Empty<string>();
        await Exec(owner, "SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { origin },operatorNetworks,Guid.NewGuid(),0L);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin,"SELECT claim_token FROM platform.claim_installation_work($1)",tenant))!;
        var correlation = Guid.NewGuid();
        permitId=(Guid)(await Exec(admin,"SELECT platform.issue_installation_bootstrap_permit($1,$2,$3,'manifest',$4,$5)",tenant,work,token,uri.OriginalString,correlation))!;
        var attempt = new BootstrapPermitAttempt(tenant,permitId,work,token,"manifest",uri.OriginalString,correlation);
        var client = new SafeFetchClient((_,_) => Task.FromResult(new[] { address }),certificate);
        var connector = new BootstrapPermitConnector((_,_) => Task.FromResult(new[] { address }));
        var response = await client.FetchBootstrapAsync(1024,attempt,connector,admin,default);
        Assert.Equal("fixture",Encoding.UTF8.GetString(response.Bytes.AsSpan()));
        Assert.True(observedCommitted);
        Assert.Equal(1, received);
        using var wrongKey = RSA.Create(2048);
        var wrongRequest = new CertificateRequest("CN=wrong.example",wrongKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var wrongRoot = wrongRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1));
        var badCorrelation = Guid.NewGuid();
        var badPermit = (Guid)(await Exec(admin,"SELECT platform.issue_installation_bootstrap_permit($1,$2,$3,'manifest',$4,$5)",tenant,work,token,uri.OriginalString,badCorrelation))!;
        var badAttempt = new BootstrapPermitAttempt(tenant,badPermit,work,token,"manifest",uri.OriginalString,badCorrelation);
        var untrusted = new SafeFetchClient((_,_) => Task.FromResult(new[] { address }),wrongRoot);
        var failure = await Assert.ThrowsAsync<ManifestFetchException>(() => untrusted.FetchBootstrapAsync(1024,badAttempt,connector,admin,default));
        Assert.Equal(FetchFailure.Transport, failure.Reason);
        Assert.Equal(1, received);
        Assert.Equal(true, await Exec(owner,"SELECT consumed_at IS NOT NULL FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,badPermit));
    }

    [Fact]
    public async Task Bootstrap_connector_opens_socket_only_after_definite_consumption_commit()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.issue_installation_bootstrap_permit(uuid,uuid,bigint,text,text,uuid),platform.consume_installation_bootstrap_permit(uuid,uuid,uuid,bigint,text,text,uuid),platform.consume_installation_bootstrap_with_policy(uuid,uuid,uuid,bigint,text,text,uuid) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", new[] { "https://module.example" },Guid.NewGuid(),0L);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, "SET synchronous_commit=off");
        await Exec(owner, "CREATE FUNCTION platform.test_permit_durable_setting() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF current_setting('synchronous_commit')<>'on' THEN RAISE EXCEPTION 'non-durable'; END IF; RETURN NEW; END $$");
        await Exec(owner, "CREATE TRIGGER test_permit_durable_setting BEFORE UPDATE ON platform.installation_bootstrap_permits FOR EACH ROW EXECUTE FUNCTION platform.test_permit_durable_setting()");
        var token = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        var uri = new Uri("https://module.example/manifest.json");
        async Task<BootstrapPermitAttempt> Issue()
        {
            var correlation = Guid.NewGuid();
            var permit = (Guid)(await Exec(admin, "SELECT platform.issue_installation_bootstrap_permit($1,$2,$3,'manifest',$4,$5)",tenant,work,token,uri.OriginalString,correlation))!;
            return new(tenant,permit,work,token,"manifest",uri.OriginalString,correlation);
        }
        var opened = 0;
        var first = await Issue();
        var connector = new BootstrapPermitConnector((_,_) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),
            async (_,_,_) => { Assert.Equal(true, await Exec(owner,"SELECT consumed_at IS NOT NULL FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,first.PermitId)); opened++; return Stream.Null; });
        await connector.ConnectAsync(uri,first,admin,default);
        Assert.Equal(1, opened);
        await Exec(owner, "CREATE FUNCTION platform.test_permit_commit_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected'; END $$");
        await Exec(owner, "CREATE CONSTRAINT TRIGGER test_permit_commit_failure AFTER UPDATE ON platform.installation_bootstrap_permits DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION platform.test_permit_commit_failure()");
        var failed = await Issue();
        await Assert.ThrowsAsync<InvalidOperationException>(() => connector.ConnectAsync(uri,failed,admin,default));
        Assert.Equal(1, opened);
        Assert.Equal(DBNull.Value, await Exec(owner,"SELECT consumed_at FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,failed.PermitId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => connector.ConnectAsync(uri,failed,admin,default));
        await Exec(owner, "DROP TRIGGER test_permit_commit_failure ON platform.installation_bootstrap_permits");
        var unknown = await Issue();
        var uncertain = new BootstrapPermitConnector((_,_) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),
            (_,_,_) => { opened++; return Task.FromResult<Stream>(Stream.Null); },
            async (tx,ct) => { await tx.CommitAsync(ct); throw new IOException("simulated lost commit response"); });
        await Assert.ThrowsAsync<InvalidOperationException>(() => uncertain.ConnectAsync(uri,unknown,admin,default));
        Assert.Equal(1, opened);
        Assert.Equal(true, await Exec(owner,"SELECT consumed_at IS NOT NULL FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,unknown.PermitId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => uncertain.ConnectAsync(uri,unknown,admin,default));
        var mixed = await Issue();
        var badDns = new BootstrapPermitConnector((_,_) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Loopback }), (_,_,_) => { opened++; return Task.FromResult<Stream>(Stream.Null); });
        var denied = await Assert.ThrowsAsync<ManifestFetchException>(() => badDns.ConnectAsync(uri,mixed,admin,default));
        Assert.Equal(FetchFailure.AddressDenied, denied.Reason);
        Assert.Equal(1, opened);
        Assert.Equal(DBNull.Value, await Exec(owner,"SELECT consumed_at FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,mixed.PermitId));
        var delayed = await Issue();
        var slowCommit = new BootstrapPermitConnector((_,_) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),
            (_,_,_) => { opened++; return Task.FromResult<Stream>(Stream.Null); },
            async (tx,ct) => { await tx.CommitAsync(ct); await Task.Delay(TimeSpan.FromMilliseconds(5200),ct); });
        var expired = await Assert.ThrowsAsync<InvalidOperationException>(() => slowCommit.ConnectAsync(uri,delayed,admin,default));
        Assert.Equal("INSTALL_PERMIT_EXPIRED", expired.Message);
        Assert.Equal(1, opened);
        var revoked = await Issue();
        await Exec(owner, "UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        var deniedActor = await Assert.ThrowsAsync<InvalidOperationException>(() => connector.ConnectAsync(uri,revoked,admin,default));
        Assert.Equal("INSTALL_PERMIT_DENIED", deniedActor.Message);
        Assert.Equal(1, opened);
    }

    [Fact]
    public async Task Bootstrap_permit_consumption_is_one_use_expiring_and_exactly_bound()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.issue_installation_bootstrap_permit(uuid,uuid,bigint,text,text,uuid),platform.consume_installation_bootstrap_permit(uuid,uuid,uuid,bigint,text,text,uuid) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", new[] { "https://module.example" },Guid.NewGuid(),0L);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        var correlation = Guid.NewGuid();
        var permit = (Guid)(await Exec(admin, "SELECT platform.issue_installation_bootstrap_permit($1,$2,$3,'manifest','https://module.example/manifest.json',$4)", tenant,work,token,correlation))!;
        async Task<bool> Consume(Guid selected,Guid id,long claim,string kind,string destination,Guid corr)
        {
            await using var c = new NpgsqlConnection(db.AdminConnectionString); await c.OpenAsync();
            await Exec(c, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
            return (bool)(await Exec(c, "SELECT platform.consume_installation_bootstrap_permit($1,$2,$3,$4,$5,$6,$7)", selected,id,work,claim,kind,destination,corr))!;
        }
        Assert.False(await Consume(other,permit,token,"manifest","https://module.example/manifest.json",correlation));
        Assert.False(await Consume(tenant,permit,token+1,"manifest","https://module.example/manifest.json",correlation));
        Assert.False(await Consume(tenant,permit,token,"sidecar","https://module.example/manifest.json",correlation));
        Assert.False(await Consume(tenant,permit,token,"manifest","https://module.example/other.json",correlation));
        Assert.False(await Consume(tenant,permit,token,"manifest","https://module.example/manifest.json",Guid.NewGuid()));
        await using var snapshot = new NpgsqlConnection(db.MigrationConnectionString); await snapshot.OpenAsync();
        await using var snapshotTx = await snapshot.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await Exec(snapshot, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        Assert.Equal(0L, await Exec(snapshot, "SELECT count(*) FROM platform.installation_bootstrap_permits WHERE consumed_at IS NOT NULL"));
        var outcomes = await Task.WhenAll(Enumerable.Range(0,8).Select(_ => Consume(tenant,permit,token,"manifest","https://module.example/manifest.json",correlation)));
        Assert.Single(outcomes.Where(x => x));
        var downSql = context.GetService<IMigrator>().GenerateScript("20261128170000_InstallationBootstrapConsumption", "20261128160000_InstallationEgressAlabelGuard", MigrationsSqlGenerationOptions.NoTransactions);
        await using var down = new NpgsqlCommand(downSql,snapshot,snapshotTx);
        var stale = await Assert.ThrowsAsync<PostgresException>(() => down.ExecuteNonQueryAsync());
        Assert.Contains("read committed", stale.MessageText);
        await snapshotTx.RollbackAsync();
        var populated = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128160000_InstallationEgressAlabelGuard"));
        Assert.Contains("forward fix", populated.MessageText);
        var oldCorrelation = Guid.NewGuid();
        var expired = (Guid)(await Exec(admin, "SELECT platform.issue_installation_bootstrap_permit($1,$2,$3,'manifest','https://module.example/manifest.json',$4)", tenant,work,token,oldCorrelation))!;
        await using (var expire = await owner.BeginTransactionAsync())
        {
            await Exec(owner, "UPDATE platform.installation_bootstrap_permits SET issued_at=clock_timestamp()-interval '6 seconds',expires_at=clock_timestamp()-interval '2 seconds' WHERE tenant_id=$1 AND id=$2", tenant,expired);
            var waiting = Consume(tenant,expired,token,"manifest","https://module.example/manifest.json",oldCorrelation);
            Assert.NotSame(waiting, await Task.WhenAny(waiting,Task.Delay(250)));
            await expire.CommitAsync();
            Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(4)));
        }
        var inFlightCorrelation = Guid.NewGuid();
        var inFlight = (Guid)(await Exec(admin, "SELECT platform.issue_installation_bootstrap_permit($1,$2,$3,'manifest','https://module.example/manifest.json',$4)", tenant,work,token,inFlightCorrelation))!;
        var corruptCorrelation = Guid.NewGuid();
        var corrupt = (Guid)(await Exec(admin, "SELECT platform.issue_installation_bootstrap_permit($1,$2,$3,'manifest','https://module.example/manifest.json',$4)", tenant,work,token,corruptCorrelation))!;
        await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", Array.Empty<string>(),Guid.NewGuid(),1L);
        Assert.True(await Consume(tenant,inFlight,token,"manifest","https://module.example/manifest.json",inFlightCorrelation));
        await Exec(owner, "UPDATE platform.installation_egress_policy_history SET allowed_origins=ARRAY['https://other.example'] WHERE revision=1");
        Assert.False(await Consume(tenant,corrupt,token,"manifest","https://module.example/manifest.json",corruptCorrelation));
    }


    [Fact]
    public async Task Alabel_guard_upgrade_refuses_preexisting_alabel_policy()
    {
        await Exec(owner,"DELETE FROM platform.installation_work WHERE tenant_id=$1",tenant);
        await Exec(owner,"DELETE FROM platform.installations WHERE tenant_id=$1",tenant);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261128150000_InstallationEgressPolicyProfile");
        Assert.Equal(1L, await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", new[] { "https://xn--bcher-kva.example" },Guid.NewGuid(),0L));
        var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync());
        Assert.Contains("A-label policy requires reviewed migration", error.MessageText);
        Assert.Equal(1L, await Exec(owner, "SELECT count(*) FROM platform.installation_egress_policy_history"));
    }

    [Fact]
    public async Task Policy_database_rejects_pseudo_alabels_and_currently_fails_closed_on_valid_alabels()
    {
        foreach (var origin in new[] { "https://xn--a.example", "https://xn--bcher-kva.example" })
            await Assert.ThrowsAsync<PostgresException>(() => Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", new[] { origin },Guid.NewGuid(),0L));
        Assert.Equal(0L, await Exec(owner, "SELECT revision FROM platform.installation_egress_policy_head"));
    }

    [Fact]
    public async Task Egress_policy_accepts_only_canonical_origins_and_keeps_exact_revision_history()
    {
        var first = new[] { "https://module.example", "https://[2001:db8::1]:8443", "https://192.0.2.1" };
        Assert.Equal(1L, await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", first,Guid.NewGuid(),0L));
        foreach (var invalid in new[] { "https://MODULE.example", "https://module.example:443", "https://127.1", "https://[::ffff:192.0.2.1]", "https://münich.example", "https://example.test.", "https://example.test/path", "https://example.test?x=1", "https://example.test:0444" })
            await Assert.ThrowsAsync<PostgresException>(() => Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", new[] { invalid },Guid.NewGuid(),1L));
        Assert.Equal(2L, await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", new[] { "https://other.example" },Guid.NewGuid(),1L));
        Assert.Equal(first, (string[])(await Exec(owner, "SELECT allowed_origins FROM platform.installation_egress_policy_history WHERE revision=1"))!);
        Assert.Equal(true, await Exec(owner, "SELECT content_hash=sha256(convert_to(array_to_json(allowed_origins)::text,'UTF8')) FROM platform.installation_egress_policy_history WHERE revision=1"));
        await Exec(owner, "CREATE FUNCTION platform.test_policy_history_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected'; END $$");
        await Exec(owner, "CREATE TRIGGER test_policy_history_failure BEFORE INSERT ON platform.installation_egress_policy_history FOR EACH ROW EXECUTE FUNCTION platform.test_policy_history_failure()");
        await Assert.ThrowsAsync<PostgresException>(() => Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", new[] { "https://module.example" },Guid.NewGuid(),2L));
        Assert.Equal(2L, await Exec(owner, "SELECT revision FROM platform.installation_egress_policy_head"));
        Assert.Equal(2L, await Exec(owner, "SELECT count(*) FROM platform.installation_egress_policy_history"));
        var downgrade = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128140000_InstallationBootstrapPermits"));
        Assert.Contains("forward fix", downgrade.MessageText);
    }

    [Fact]
    public async Task Policy_profile_upgrade_rejects_history_without_original_content()
    {
        await Exec(owner,"DELETE FROM platform.installation_work WHERE tenant_id=$1",tenant);
        await Exec(owner,"DELETE FROM platform.installations WHERE tenant_id=$1",tenant);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261128140000_InstallationBootstrapPermits");
        await using var snapshot = new NpgsqlConnection(db.MigrationConnectionString); await snapshot.OpenAsync();
        await using var tx = await snapshot.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        Assert.Equal(0L, await Exec(snapshot, "SELECT count(*) FROM platform.installation_egress_policy_history"));
        Assert.Equal(1L, await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", new[] { "https://module.example" },Guid.NewGuid(),0L));
        var sql = migrator.GenerateScript("20261128140000_InstallationBootstrapPermits", "20261128150000_InstallationEgressPolicyProfile", MigrationsSqlGenerationOptions.NoTransactions);
        await using var command = new NpgsqlCommand(sql,snapshot,tx);
        var stale = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Contains("read committed", stale.MessageText);
        await tx.RollbackAsync();
        var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync());
        Assert.Contains("reviewed migration", error.MessageText);
        Assert.Equal(1L, await Exec(owner, "SELECT count(*) FROM platform.installation_egress_policy_history"));
    }

    [Fact]
    public async Task Bootstrap_readiness_rejects_app_privilege_and_permit_rls_drift()
    {
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.issue_installation_bootstrap_permit(uuid,uuid,bigint,text,text,uuid) TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Exec(owner, $"REVOKE EXECUTE ON FUNCTION platform.issue_installation_bootstrap_permit(uuid,uuid,bigint,text,text,uuid) FROM {PostgresFixture.Quote(db.ApplicationRole)}");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.consume_installation_bootstrap_permit(uuid,uuid,uuid,bigint,text,text,uuid) TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Exec(owner, $"REVOKE EXECUTE ON FUNCTION platform.consume_installation_bootstrap_permit(uuid,uuid,uuid,bigint,text,text,uuid) FROM {PostgresFixture.Quote(db.ApplicationRole)}");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.consume_installation_bootstrap_with_policy(uuid,uuid,uuid,bigint,text,text,uuid) TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Exec(owner, $"REVOKE EXECUTE ON FUNCTION platform.consume_installation_bootstrap_with_policy(uuid,uuid,uuid,bigint,text,text,uuid) FROM {PostgresFixture.Quote(db.ApplicationRole)}");
        await Exec(owner, "ALTER TABLE platform.installation_bootstrap_permits NO FORCE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
    }

    [Fact]
    public async Task Bootstrap_issuance_defaults_to_deny_and_binds_policy_actor_lease_and_exact_target()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.issue_installation_bootstrap_permit(uuid,uuid,bigint,text,text,uuid) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        async Task<object?> Issue(string kind,string target,long claim) => await Exec(admin,
            "SELECT platform.issue_installation_bootstrap_permit($1,$2,$3,$4,$5,$6)", tenant,work,claim,kind,target,Guid.NewGuid());
        Assert.Equal(DBNull.Value, await Issue("manifest","https://module.example/manifest.json",token));
        await using var snapshot = new NpgsqlConnection(db.MigrationConnectionString); await snapshot.OpenAsync();
        await using var snapshotTx = await snapshot.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        Assert.Equal(0L, await Exec(snapshot, "SELECT count(*) FROM platform.installation_egress_policy_history"));
        Assert.Equal(1L, await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", new[] { "https://other.example" },Guid.NewGuid(),0L));
        Assert.Equal(DBNull.Value, await Issue("manifest","https://module.example/manifest.json",token));
        Assert.Equal(2L, await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", new[] { "https://module.example" },Guid.NewGuid(),1L));
        Assert.Equal(DBNull.Value, await Issue("manifest","https://module.example/other.json",token));
        Assert.Equal(DBNull.Value, await Issue("sidecar","https://module.example/manifest.json",token));
        Assert.Equal(DBNull.Value, await Issue("manifest","https://module.example/manifest.json",token+1));
        Assert.Equal(DBNull.Value, await Exec(admin, "SELECT platform.issue_installation_bootstrap_permit($1,$2,$3,NULL,'https://module.example/manifest.json',$4)",tenant,work,token,Guid.NewGuid()));
        await Exec(owner, "UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        Assert.Equal(DBNull.Value, await Issue("manifest","https://module.example/manifest.json",token));
        await Exec(owner, "UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        var permit = Assert.IsType<Guid>(await Issue("sidecar","https://module.example/manifest.json.sig.json",token));
        Assert.Equal(true, await Exec(owner, "SELECT expires_at > clock_timestamp() AND expires_at <= clock_timestamp()+interval '5 seconds' FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND id=$2",tenant,permit));
        await using var revoke = await owner.BeginTransactionAsync();
        await Exec(owner, "SELECT platform.replace_installation_egress_policy($1,$2,$3)", Array.Empty<string>(),Guid.NewGuid(),2L);
        var duringRevoke = Issue("manifest","https://module.example/manifest.json",token);
        Assert.NotSame(duringRevoke, await Task.WhenAny(duringRevoke,Task.Delay(250)));
        await revoke.CommitAsync();
        Assert.Equal(DBNull.Value, await duringRevoke.WaitAsync(TimeSpan.FromSeconds(4)));
        var sql = context.GetService<IMigrator>().GenerateScript("20261128140000_InstallationBootstrapPermits", "20261128130000_InstallationConsentReverification", MigrationsSqlGenerationOptions.NoTransactions);
        await using var down = new NpgsqlCommand(sql,snapshot,snapshotTx);
        var stale = await Assert.ThrowsAsync<PostgresException>(() => down.ExecuteNonQueryAsync());
        Assert.Contains("read committed", stale.MessageText);
        await snapshotTx.RollbackAsync();
        var populated = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128130000_InstallationConsentReverification"));
        Assert.Contains("forward fix", populated.MessageText);
    }

    [Fact]
    public async Task Consent_adapter_reverifies_current_signature_and_allows_benign_trust_revision()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "../../../../Contract/fixtures/wave3-publisher/manifest.json");
        var document = JsonNode.Parse(await File.ReadAllBytesAsync(fixture))!;
        document["actions"]![0]!["inputSchema"]!["uri"] = "https://schemas.example.net/input.json";
        var body = Encoding.UTF8.GetBytes(document.ToJsonString());
        using var signingKey = Key.Create(SignatureAlgorithm.Ed25519);
        var rawKey = signingKey.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        var signature = SignatureAlgorithm.Ed25519.Sign(signingKey, body);
        var sidecarBytes = JsonSerializer.SerializeToUtf8Bytes(new { algorithm="Ed25519", keyId="key-1", signature=Base64Url.EncodeToString(signature) });
        byte[] Snapshot(string status, bool unrelated = false)
        {
            var entries = new List<object> { new { moduleId="com.example.demo", keyId="key-1", publicKey=Convert.ToBase64String(rawKey), status, allowedOrigins=new[] { "https://demo.example.net" } } };
            if (unrelated) entries.Add(new { moduleId="com.example.other", keyId="other-key", publicKey=Convert.ToBase64String(rawKey), status="active", allowedOrigins=new[] { "https://other.example.net" } });
            return JsonSerializer.SerializeToUtf8Bytes(new { publishers=entries, namespaces=new[] { new { moduleId="com.example.demo", prefix="demo." } } });
        }
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, "UPDATE platform.installations SET manifest_url='https://demo.example.net/manifest.json' WHERE tenant_id=$1", tenant);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.lock_installation_actor(uuid,uuid),platform.lock_installation_trust(),platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text),platform.lock_installation_consent_actors(uuid,uuid,text,text),platform.lock_installation_consent_proof(uuid,uuid),platform.store_reverified_installation_consent(uuid,uuid,text,text,bigint,text,text[],uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", Snapshot("active"), Guid.NewGuid(), 0L);
        await Exec(admin, "SET log_parameter_max_length=0; SET log_parameter_max_length_on_error=0");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        var manifest = new FetchResult([.. body], new Uri("https://demo.example.net/manifest.json"));
        var sidecar = new FetchResult([.. sidecarBytes], new Uri("https://demo.example.net/manifest.json.sig.json"));
        await using (var tx = await admin.BeginTransactionAsync()) { Assert.True(await InstallationSignedManifestStore.StoreAsync(admin,tx,tenant,work,token,manifest,sidecar,default)); await tx.CommitAsync(); }
        var id = (Guid)(await Exec(owner, "SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2", tenant,work))!;
        var hash = Convert.ToHexStringLower(SHA256.HashData(body));
        var origins = new[] { "https://schemas.example.net" };
        await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", Snapshot("revoked"), Guid.NewGuid(), 1L);
        await using (var tx = await admin.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<PublisherVerificationException>(() => InstallationEgressConsentStore.StoreAsync(admin,tx,tenant,id,"issuer","subject",2,hash,origins,Guid.NewGuid(),default));
            await tx.RollbackAsync();
        }
        await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", Snapshot("active", unrelated:true), Guid.NewGuid(), 2L);
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','admin2','active','fixture')");
        await Exec(owner, "INSERT INTO platform.memberships(tenant_id,id,issuer,subject,role,status,version) VALUES($1,$2,'issuer','admin2','admin','active',1)", tenant, Guid.NewGuid());
        await Exec(owner, "UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        await using (var tx = await admin.BeginTransactionAsync())
        {
            Assert.Equal("forbidden", await InstallationEgressConsentStore.StoreAsync(admin,tx,tenant,id,"issuer","admin2",2,hash,origins,Guid.NewGuid(),default));
            await tx.RollbackAsync();
        }
        await Exec(owner, "UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        var originalScopes = (string[])(await Exec(owner, "SELECT requested_scopes FROM platform.installation_manifest_snapshots WHERE tenant_id=$1 AND installation_id=$2", tenant,id))!;
        await Exec(owner, "UPDATE platform.installation_manifest_snapshots SET requested_scopes=ARRAY['tampered.scope'] WHERE tenant_id=$1 AND installation_id=$2", tenant,id);
        await using (var tx = await admin.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => InstallationEgressConsentStore.StoreAsync(admin,tx,tenant,id,"issuer","admin2",2,hash,origins,Guid.NewGuid(),default));
            await tx.RollbackAsync();
        }
        await Exec(owner, "UPDATE platform.installation_manifest_snapshots SET requested_scopes=$3 WHERE tenant_id=$1 AND installation_id=$2", tenant,id,originalScopes);
        await using (var tx = await admin.BeginTransactionAsync())
        {
            Assert.Equal("conflict", await InstallationEgressConsentStore.StoreAsync(admin,tx,tenant,id,"issuer","admin2",2,hash,["https://other.example"],Guid.NewGuid(),default));
            await tx.RollbackAsync();
        }
        await using (var tx = await admin.BeginTransactionAsync())
        {
            Assert.Equal("stale", await InstallationEgressConsentStore.StoreAsync(admin,tx,tenant,id,"issuer","subject",1,hash,origins,Guid.NewGuid(),default));
            await tx.RollbackAsync();
        }
        await using (var tx = await admin.BeginTransactionAsync())
        {
            Assert.Equal("accepted", await InstallationEgressConsentStore.StoreAsync(admin,tx,tenant,id,"issuer","subject",2,hash,origins,Guid.NewGuid(),default));
            await tx.RollbackAsync();
        }
        Assert.Equal(0L, await Exec(owner, "SELECT count(*) FROM platform.installation_egress_consents WHERE tenant_id=$1", tenant));
        await using (var tx = await admin.BeginTransactionAsync())
        {
            Assert.Equal("accepted", await InstallationEgressConsentStore.StoreAsync(admin,tx,tenant,id,"issuer","subject",2,hash,origins,Guid.NewGuid(),default));
            var revoke = Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", Snapshot("revoked"), Guid.NewGuid(), 3L);
            Assert.NotSame(revoke, await Task.WhenAny(revoke, Task.Delay(250)));
            await tx.CommitAsync();
            Assert.Equal(4L, await revoke.WaitAsync(TimeSpan.FromSeconds(4)));
        }
        Assert.Equal(1L, await Exec(owner, "SELECT trust_revision FROM platform.installation_manifest_snapshots WHERE tenant_id=$1", tenant));
        Assert.Equal("fetching_schemas", await Exec(owner, "SELECT phase FROM platform.installations WHERE tenant_id=$1", tenant));
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.get_installation_schema_candidate(uuid,uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "UPDATE platform.installation_work SET state='leased',lease_until=clock_timestamp()+interval '1 minute',claim_token=claim_token+1 WHERE tenant_id=$1 AND id=$2", tenant, work);
        token = (long)(await Exec(owner, "SELECT claim_token FROM platform.installation_work WHERE tenant_id=$1 AND id=$2", tenant, work))!;
        await using (var tx = await admin.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<PublisherVerificationException>(() => InstallationSchemaCandidateReader.ReadAsync(admin,tx,tenant,work,token,default));
            await tx.RollbackAsync();
        }
        await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", Snapshot("active", unrelated:true), Guid.NewGuid(), 4L);
        await using (var tx = await admin.BeginTransactionAsync())
        {
            var candidate = await InstallationSchemaCandidateReader.ReadAsync(admin,tx,tenant,work,token,default);
            Assert.NotNull(candidate);
            Assert.Contains(candidate.SchemaReferences, reference => reference.Uri.Host == "schemas.example.net");
            await tx.RollbackAsync();
        }
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.issue_installation_schema_permit(uuid,uuid,bigint,text,bytea,text,bigint,uuid,bytea) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)", new[] { "https://other.example.net" }, Array.Empty<string>(), Guid.NewGuid(),0L);
        await using (var tx = await admin.BeginTransactionAsync())
        {
            Assert.Null(await InstallationSchemaPermitIssuer.IssueAsync(admin,tx,tenant,work,token,"https://schemas.example.net/input.json",Guid.NewGuid(),SHA256.HashData("fixture"u8.ToArray()),default));
            await tx.RollbackAsync();
        }
        await Exec(owner, "SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)", new[] { "https://schemas.example.net" }, Array.Empty<string>(), Guid.NewGuid(),1L);
        var permitNonce = RandomNumberGenerator.GetBytes(32);
        var permitCorrelation = Guid.NewGuid();
        Guid schemaPermit;
        await using (var tx = await admin.BeginTransactionAsync())
        {
            var nonce = SHA256.HashData(permitNonce);
            await Assert.ThrowsAsync<InvalidOperationException>(() => InstallationSchemaPermitIssuer.IssueAsync(admin,tx,tenant,work,token,"https://schemas.example.net/not-signed.json",Guid.NewGuid(),nonce,default));
            schemaPermit = Assert.IsType<Guid>(await InstallationSchemaPermitIssuer.IssueAsync(admin,tx,tenant,work,token,"https://schemas.example.net/input.json",permitCorrelation,nonce,default));
            await tx.CommitAsync();
        }
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.consume_installation_schema_permit(uuid,uuid,uuid,bigint,bytea,uuid,bytea) TO {PostgresFixture.Quote(workerRole)}");
        var targetHash = SHA256.HashData(Encoding.UTF8.GetBytes("https://schemas.example.net/input.json"));
        async Task<object?> Consume(byte[] target, byte[] nonce) => await Exec(admin,"SELECT remaining_micros FROM platform.consume_installation_schema_permit($1,$2,$3,$4,$5,$6,$7)",tenant,schemaPermit,work,token,target,permitCorrelation,nonce);
        Assert.Null(await Consume(targetHash,new byte[32]));
        Assert.Null(await Consume(new byte[32],permitNonce));
        Assert.True(Assert.IsType<long>(await Consume(targetHash,permitNonce)) > 0);
        Assert.Null(await Consume(targetHash,permitNonce));
        await using (var tx = await admin.BeginTransactionAsync())
        {
            schemaPermit = Assert.IsType<Guid>(await InstallationSchemaPermitIssuer.IssueAsync(admin,tx,tenant,work,token,"https://schemas.example.net/input.json",permitCorrelation,SHA256.HashData(permitNonce),default));
            await tx.CommitAsync();
        }
        await Exec(owner,"UPDATE platform.installation_schema_permits SET issued_at=t.n-interval '10 seconds',expires_at=t.n-interval '6 seconds' FROM (SELECT clock_timestamp() AS n) t WHERE tenant_id=$1 AND id=$2",tenant,schemaPermit);
        Assert.Null(await Consume(targetHash,permitNonce));
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes("https://schemas.example.net/input.json")), await Exec(owner,"SELECT target_hash FROM platform.installation_schema_permits WHERE tenant_id=$1 AND id=$2",tenant,schemaPermit));
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.bootstrap_sensitive_logging_safe() TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, "RESET ROLE");
        await Exec(admin, $"ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length='0'; ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length_on_error='0'");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        var connected = 0; Guid connectedPermit = default;
        async Task<Stream> Open(IPAddress address,int port,CancellationToken ct)
        {
            Assert.Equal(IPAddress.Parse("8.8.8.8"),address);
            Assert.Equal(true,await Exec(owner,"SELECT consumed_at IS NOT NULL FROM platform.installation_schema_permits WHERE tenant_id=$1 AND id=$2",tenant,connectedPermit));
            connected++; return new MemoryStream();
        }
        await using (var capability = new SchemaCapabilityClient(connectionString,(_,_) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),Open))
        {
            using var attempt = await capability.IssueAsync(tenant,work,token,"https://schemas.example.net/input.json",Guid.NewGuid(),default);
            connectedPermit=attempt.PermitId;
            await using var stream = await capability.ConnectAsync(attempt,default);
            Assert.Equal(1,connected);
            await Assert.ThrowsAsync<InvalidOperationException>(() => capability.ConnectAsync(attempt,default));
        }
        await using (var capability = new SchemaCapabilityClient(connectionString,(_,_) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8"),IPAddress.Loopback }),Open))
        {
            using var attempt = await capability.IssueAsync(tenant,work,token,"https://schemas.example.net/input.json",Guid.NewGuid(),default);
            var denied = await Assert.ThrowsAsync<ManifestFetchException>(() => capability.ConnectAsync(attempt,default));
            Assert.Equal(FetchFailure.AddressDenied,denied.Reason);
            Assert.True(attempt.SecretDiscarded);
            Assert.Equal(1,connected);
        }
        // A real lost COMMIT acknowledgement must not let the schema connector open a socket.
        await using (var issuer = new SchemaCapabilityClient(connectionString,(_,_) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") })))
        {
            using var attempt = await issuer.IssueAsync(tenant,work,token,"https://schemas.example.net/input.json",Guid.NewGuid(),default);
            var options = new NpgsqlConnectionStringBuilder(connectionString) { SslMode=SslMode.Disable };
            await using var proxy = await PostgresCommitDropProxy.StartAsync(options.Host,options.Port);
            options.Host="127.0.0.1"; options.Port=proxy.Port;
            await using var consumer = new SchemaCapabilityClient(options.ConnectionString,(_,_) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }),Open);
            proxy.DropNextCommitAcknowledgement();
            var unknown = await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.ConnectAsync(attempt,default));
            Assert.Equal("INSTALL_PERMIT_COMMIT_UNKNOWN",unknown.Message);
            Assert.True(proxy.DroppedCommit); Assert.True(attempt.SecretDiscarded); Assert.Equal(1,connected);
            await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.ConnectAsync(attempt,default));
            Assert.Equal(true,await Exec(owner,"SELECT consumed_at IS NOT NULL FROM platform.installation_schema_permits WHERE tenant_id=$1 AND id=$2",tenant,attempt.PermitId));
        }
        var permitDowngrade = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128290000_InstallationSchemaPolicyLock"));
        Assert.Contains("forward fix", permitDowngrade.MessageText);
        Assert.Equal(true,await Exec(owner,"SELECT to_regprocedure('platform.get_installation_schema_summary(uuid,uuid)') IS NOT NULL"));
        await Exec(owner, "UPDATE platform.installation_manifest_snapshots SET sidecar_bytes=convert_to('{}','UTF8'),sidecar_hash=encode(sha256(convert_to('{}','UTF8')),'hex') WHERE tenant_id=$1 AND installation_id=$2",tenant,id);
        await using (var tx = await admin.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<PublisherVerificationException>(() => InstallationSchemaCandidateReader.ReadAsync(admin,tx,tenant,work,token,default));
            await tx.RollbackAsync();
        }
    }

    [Fact]
    public async Task Readiness_rejects_egress_consent_privilege_and_rls_drift()
    {
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.store_installation_egress_consent(uuid,uuid,text,text,bigint,text,text[],uuid) TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Exec(owner, $"REVOKE EXECUTE ON FUNCTION platform.store_installation_egress_consent(uuid,uuid,text,text,bigint,text,text[],uuid) FROM {PostgresFixture.Quote(db.ApplicationRole)}");
        await Exec(owner, "ALTER TABLE platform.installation_egress_consents NO FORCE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
    }

    [Fact]
    public async Task Consent_concurrency_has_one_winner_and_trust_change_blocks_old_snapshot()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", "fixture"u8.ToArray(), Guid.NewGuid(), 0L);
        var id = (Guid)(await Exec(owner, "SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2", tenant, work))!;
        await Exec(owner, "UPDATE platform.installations SET phase='awaiting_egress_consent',revision=2 WHERE tenant_id=$1 AND id=$2", tenant,id);
        await Exec(owner, "INSERT INTO platform.installation_manifest_snapshots(tenant_id,installation_id,manifest_bytes,manifest_hash,module_id,version,requested_scopes,requested_origins,schema_origins,trust_revision,sidecar_bytes,sidecar_hash,publisher_key_id,sidecar_url) VALUES($1,$2,convert_to('fixture','UTF8'),repeat('a',64),'com.example.demo','1.0.0',ARRAY['demo.read'],ARRAY['https://schema.example'],ARRAY['https://schema.example'],1,convert_to('fixture','UTF8'),encode(sha256(convert_to('fixture','UTF8')),'hex'),'fixture-key','https://module.example/manifest.json.sig.json')", tenant,id);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.store_installation_egress_consent(uuid,uuid,text,text,bigint,text,text[],uuid) TO {PostgresFixture.Quote(workerRole)}");
        async Task<string> Consent()
        {
            await using var connection = new NpgsqlConnection(db.AdminConnectionString); await connection.OpenAsync();
            await Exec(connection, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
            return (string)(await Exec(connection, "SELECT platform.store_installation_egress_consent($1,$2,'issuer','subject',2::bigint,$3,$4,$5)", tenant,id,new string('a',64),new[] { "https://schema.example" },Guid.NewGuid()))!;
        }
        await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", "changed"u8.ToArray(), Guid.NewGuid(), 1L);
        Assert.Equal("trust_changed", await Consent());
        Assert.Equal(0L, await Exec(owner, "SELECT count(*) FROM platform.installation_egress_consents WHERE tenant_id=$1", tenant));
        await Exec(owner, "UPDATE platform.installation_manifest_snapshots SET trust_revision=2 WHERE tenant_id=$1 AND installation_id=$2", tenant,id);
        var outcomes = await Task.WhenAll(Consent(), Consent());
        Assert.Equal(new[] { "accepted", "stale" }, outcomes.Order(StringComparer.Ordinal));
        Assert.Equal(1L, await Exec(owner, "SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.egress_consent'", tenant));
    }

    [Fact]
    public async Task Schema_candidate_read_requires_exact_consent_actor_and_lease()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", "fixture"u8.ToArray(), Guid.NewGuid(), 0L);
        var id = (Guid)(await Exec(owner, "SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2", tenant, work))!;
        await Exec(owner, "UPDATE platform.installations SET phase='awaiting_egress_consent',revision=2 WHERE tenant_id=$1 AND id=$2", tenant,id);
        await Exec(owner, "UPDATE platform.installation_work SET state='leased',claim_token=1,lease_until=clock_timestamp()+interval '60 seconds' WHERE tenant_id=$1 AND id=$2", tenant,work);
        await Exec(owner, "INSERT INTO platform.installation_manifest_snapshots(tenant_id,installation_id,manifest_bytes,manifest_hash,module_id,version,requested_scopes,requested_origins,schema_origins,trust_revision,sidecar_bytes,sidecar_hash,publisher_key_id,sidecar_url) VALUES($1,$2,convert_to('fixture','UTF8'),repeat('a',64),'com.example.demo','1.0.0',ARRAY['demo.read'],ARRAY['https://schema.example'],ARRAY['https://schema.example'],1,convert_to('fixture','UTF8'),encode(sha256(convert_to('fixture','UTF8')),'hex'),'fixture-key','https://module.example/manifest.json.sig.json')", tenant,id);
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.get_installation_schema_candidate(uuid,uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        async Task<object?> Read(Guid selected, long token) => await Exec(admin, "SELECT manifest_url FROM platform.get_installation_schema_candidate($1,$2,$3)", selected,work,token);
        Assert.Null(await Read(tenant,1));
        await Exec(owner, "UPDATE platform.installations SET phase='fetching_schemas',revision=3 WHERE tenant_id=$1 AND id=$2", tenant,id);
        Assert.Null(await Read(tenant,1));
        await Exec(owner, "INSERT INTO platform.installation_egress_consents(tenant_id,installation_id,manifest_hash,consent_revision,approved_origins,actor_issuer,actor_subject,correlation_id) VALUES($1,$2,repeat('a',64),2,ARRAY['https://schema.example'],'issuer','subject',$3)", tenant,id,Guid.NewGuid());
        Assert.Equal("https://module.example/manifest.json", await Read(tenant,1));
        await using (var tx = await admin.BeginTransactionAsync())
        {
            Assert.Equal("https://module.example/manifest.json", await Read(tenant,1));
            var policyChange = Exec(owner,"SELECT platform.replace_installation_egress_policy($1,$2,$3)",new[] { "https://schema.example" },Guid.NewGuid(),0L);
            Assert.NotSame(policyChange, await Task.WhenAny(policyChange,Task.Delay(250)));
            await tx.CommitAsync();
            Assert.Equal(1L, await policyChange.WaitAsync(TimeSpan.FromSeconds(4)));
        }
        Assert.Null(await Read(other,1)); Assert.Null(await Read(tenant,2));
        await Exec(owner, "UPDATE platform.installation_egress_consents SET approved_origins=ARRAY['https://wrong.example'] WHERE tenant_id=$1", tenant);
        Assert.Null(await Read(tenant,1));
        await Exec(owner, "UPDATE platform.installation_egress_consents SET approved_origins=ARRAY['https://schema.example'] WHERE tenant_id=$1", tenant);
        await Exec(owner, "UPDATE platform.installations SET revision=4 WHERE tenant_id=$1", tenant);
        Assert.Equal("https://module.example/manifest.json", await Read(tenant,1));
        await Exec(owner, "UPDATE platform.installations SET revision=3 WHERE tenant_id=$1", tenant);
        await Exec(owner, "UPDATE platform.installation_manifest_snapshots SET manifest_hash=repeat('b',64) WHERE tenant_id=$1", tenant);
        Assert.Null(await Read(tenant,1));
        await Exec(owner, "UPDATE platform.installation_manifest_snapshots SET manifest_hash=repeat('a',64) WHERE tenant_id=$1", tenant);
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','approver','active','fixture')");
        await Exec(owner, "INSERT INTO platform.memberships(tenant_id,id,issuer,subject,role,status,version) VALUES($1,$2,'issuer','approver','admin','active',1)", tenant,Guid.NewGuid());
        await Exec(owner, "UPDATE platform.installation_egress_consents SET actor_subject='approver' WHERE tenant_id=$1", tenant);
        Assert.Equal("https://module.example/manifest.json", await Read(tenant,1));
        await Exec(owner, "UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND subject='approver'", tenant);
        Assert.Null(await Read(tenant,1));
        await Exec(owner, "UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND subject='approver'", tenant);
        await Exec(owner, "UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        Assert.Null(await Read(tenant,1));
        await Exec(owner, "UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        await Exec(owner, "UPDATE platform.installation_manifest_snapshots SET schema_origins=ARRAY[]::text[] WHERE tenant_id=$1", tenant);
        Assert.Equal("https://module.example/manifest.json", await Read(tenant,1));
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        var denied = await Assert.ThrowsAsync<PostgresException>(() => Exec(app, "SELECT * FROM platform.get_installation_schema_candidate($1,$2,$3)", tenant,work,1L));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default));
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.get_installation_schema_candidate(uuid,uuid,bigint) TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema: true));
        var downgrade = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128240000_InstallationSchemaCandidate"));
        Assert.Contains("forward fix", downgrade.MessageText);
    }

    [Fact]
    public async Task Approval_identity_upgrade_binds_only_matching_existing_approval()
    {
        await Exec(owner,"DELETE FROM platform.installation_work WHERE tenant_id=$1",tenant);
        await Exec(owner,"DELETE FROM platform.installations WHERE tenant_id=$1",tenant);
        var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261128380000_InstallationActivatingSummary");
        var matching=Guid.NewGuid(); var stale=Guid.NewGuid(); var duplicate=Guid.NewGuid();
        foreach (var (id,revision,origins) in new[] { (matching,4L,Array.Empty<string>()),(stale,8L,Array.Empty<string>()),(duplicate,4L,new[] { "https://module.example","https://module.example" }) })
        {
            await Exec(owner,"INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id,phase,revision) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4,'activating',$5)",tenant,id,Guid.NewGuid(),Guid.NewGuid(),revision);
            await Exec(owner,"INSERT INTO platform.installation_manifest_snapshots(tenant_id,installation_id,manifest_bytes,manifest_hash,module_id,version,requested_scopes,requested_origins,schema_origins,trust_revision,schemas_verified) VALUES($1,$2,convert_to('fixture','UTF8'),repeat('a',64),'com.example.demo','1.0.0',ARRAY[]::text[],ARRAY['https://module.example'],ARRAY[]::text[],1,true)",tenant,id);
            await Exec(owner,"INSERT INTO platform.installation_approvals(tenant_id,installation_id,approval_revision,manifest_hash,schema_hashes,granted_scopes,approved_origins,trust_revision,actor_issuer,actor_subject,correlation_id) VALUES($1,$2,3,repeat('a',64),ARRAY[]::text[],ARRAY[]::text[],$3,1,'issuer','subject',$4)",tenant,id,origins,Guid.NewGuid());
        }
        await migrator.MigrateAsync();
        Assert.Equal(3L,await Exec(owner,"SELECT active_approval_revision FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,matching));
        Assert.Equal(DBNull.Value,await Exec(owner,"SELECT active_approval_revision FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,stale));
        Assert.Equal(DBNull.Value,await Exec(owner,"SELECT active_approval_revision FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,duplicate));
    }
    [Fact]
    public async Task Consent_identity_upgrade_backfills_matching_existing_consent()
    {
        var id = (Guid)(await Exec(owner, "SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2", tenant, work))!;
        await Exec(owner,"DELETE FROM platform.installation_work WHERE tenant_id=$1",tenant);
        await Exec(owner,"DELETE FROM platform.installations WHERE tenant_id=$1",tenant);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261128240000_InstallationSchemaCandidate");
        await Exec(owner,"INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,'https://module.example/manifest.json','issuer','subject',$3,decode(repeat('ab',32),'hex'),$4)",tenant,id,Guid.NewGuid(),Guid.NewGuid());
        await Exec(owner,"INSERT INTO platform.installation_work(tenant_id,id,installation_id) VALUES($1,$2,$3)",tenant,work,id);
        await Exec(owner, "UPDATE platform.installations SET phase='fetching_schemas',revision=3 WHERE tenant_id=$1", tenant);
        await Exec(owner, "INSERT INTO platform.installation_manifest_snapshots(tenant_id,installation_id,manifest_bytes,manifest_hash,module_id,version,requested_scopes,requested_origins,schema_origins,trust_revision) VALUES($1,$2,convert_to('fixture','UTF8'),repeat('a',64),'com.example.demo','1.0.0',ARRAY[]::text[],ARRAY['https://schema.example'],ARRAY['https://schema.example'],1)", tenant,id);
        await Exec(owner, "INSERT INTO platform.installation_egress_consents(tenant_id,installation_id,manifest_hash,consent_revision,approved_origins,actor_issuer,actor_subject,correlation_id) VALUES($1,$2,repeat('a',64),2,ARRAY['https://schema.example'],'issuer','subject',$3)", tenant,id,Guid.NewGuid());
        await migrator.MigrateAsync();
        Assert.Equal(2L, await Exec(owner, "SELECT active_consent_revision FROM platform.installations WHERE tenant_id=$1", tenant));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("concurrent")]
    [InlineData("membership-revoked")]
    [InlineData("trust-revoked")]
    public async Task Consent_worker_reverifies_intent_and_records_result_atomically(string scenario)
    {
        var fixture=Path.Combine(AppContext.BaseDirectory,"../../../../Contract/fixtures/wave3-publisher/manifest.json");
        var document=JsonNode.Parse(await File.ReadAllBytesAsync(fixture))!;
        document["actions"]![0]!["inputSchema"]!["uri"]="https://schemas.example.net/input.json";
        var body=Encoding.UTF8.GetBytes(document.ToJsonString());
        using var signingKey=Key.Create(SignatureAlgorithm.Ed25519);
        var key=signingKey.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        var signature=JsonSerializer.SerializeToUtf8Bytes(new { algorithm="Ed25519",keyId="key-1",signature=Base64Url.EncodeToString(SignatureAlgorithm.Ed25519.Sign(signingKey,body)) });
        var trust=JsonSerializer.SerializeToUtf8Bytes(new { publishers=new[] { new { moduleId="com.example.demo",keyId="key-1",publicKey=Convert.ToBase64String(key),status="active",allowedOrigins=new[] { "https://demo.example.net" } } },namespaces=new[] { new { moduleId="com.example.demo",prefix="demo." } } });
        await Exec(owner,"INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner,"UPDATE platform.installations SET manifest_url='https://demo.example.net/manifest.json' WHERE tenant_id=$1",tenant);
        await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",trust,Guid.NewGuid(),0L);
        await DatabaseRoleGrants.ApplyAsync(owner,db.ApplicationRole,default);
        await DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default);
        var workerConnection=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        await using var worker=new NpgsqlConnection(workerConnection);
        await worker.OpenAsync();
        var token=(long)(await Exec(worker,"SELECT claim_token FROM platform.claim_installation_work($1)",tenant))!;
        var source=new Uri("https://demo.example.net/manifest.json");
        await using (var tx=await worker.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            Assert.True(await InstallationSignedManifestStore.StoreAsync(worker,tx,tenant,work,token,new([.. body],source),new([.. signature],new Uri(source+".sig.json")),default));
            await tx.CommitAsync();
        }
        var installation=(Guid)(await Exec(owner,"SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work))!;
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        await Exec(app,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        var request=Assert.IsType<Guid>(await Exec(app,"SELECT platform.request_installation_consent($1,'issuer','subject',2,$2,$3,$4)",installation,Convert.ToHexStringLower(SHA256.HashData(body)),new[] { "https://schemas.example.net" },Guid.NewGuid()));
        if (scenario=="membership-revoked") await Exec(owner,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
        if (scenario=="trust-revoked") await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(trust).Replace("\"active\"","\"revoked\"",StringComparison.Ordinal)),Guid.NewGuid(),1L);
        if (scenario=="concurrent")
        {
            await using var otherWorker=new NpgsqlConnection(workerConnection); await otherWorker.OpenAsync();
            async Task<bool> Process(NpgsqlConnection connection)
            {
                try { return await InstallationConsentWorker.ProcessOneAsync(connection,tenant,default); }
                catch (BootstrapProcessingException error) when (error.Reason=="INSTALL_GUARD_REJECTED") { return false; }
            }
            var results=await Task.WhenAll(Process(worker),Process(otherWorker));
            Assert.Single(results.Where(result => result));
        }
        else if (scenario=="valid")
        {
            using var process=StartWorkerProcess(workerConnection,db.ApplicationRole);
            var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                object? result=null;
                while (!process.HasExited && !timeout.IsCancellationRequested)
                {
                    result=await Exec(owner,"SELECT result FROM platform.installation_consent_requests WHERE tenant_id=$1 AND id=$2",tenant,request);
                    if (Equals(result,"accepted")) break;
                    await Task.Delay(50,timeout.Token);
                }
                Assert.Equal("accepted",result);
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree:true); await process.WaitForExitAsync(); }
                Assert.DoesNotContain(workerPassword,await stdout); Assert.DoesNotContain(workerPassword,await stderr);
            }
        }
        else Assert.True(await InstallationConsentWorker.ProcessOneAsync(worker,tenant,default));
        if (scenario is "membership-revoked" or "trust-revoked")
        {
            Assert.Equal("awaiting_egress_consent",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
            Assert.Equal(scenario=="membership-revoked" ? "forbidden" : "trust_changed",await Exec(owner,"SELECT result FROM platform.installation_consent_requests WHERE tenant_id=$1 AND id=$2",tenant,request));
            Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_egress_consents WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
            return;
        }
        Assert.Equal("fetching_schemas",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        Assert.Equal("accepted",await Exec(app,"SELECT result FROM platform.get_installation_consent_request($1,'issuer','subject')",request));
        Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.installation_egress_consents WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
        Assert.False(await InstallationConsentWorker.ProcessOneAsync(worker,tenant,default));
    }

    [Fact]
    public async Task Credential_intent_read_upgrade_accepts_existing_prior_migration()
    {
        var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261128480000_InstallationCredentialIntents");
        await DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default);
        await migrator.MigrateAsync();
        await DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true);
    }

    [Fact]
    public async Task Approval_intent_is_tenant_scoped_and_cannot_forge_success()
    {
        await Exec(owner,"INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        var installation=(Guid)(await Exec(owner,"SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work))!;
        await Exec(owner,"UPDATE platform.installations SET phase='pending_approval',revision=3 WHERE tenant_id=$1 AND id=$2",tenant,installation);
        await Exec(owner,"INSERT INTO platform.installation_manifest_snapshots(tenant_id,installation_id,manifest_bytes,manifest_hash,module_id,version,requested_scopes,requested_origins,schema_origins,trust_revision,schemas_verified) VALUES($1,$2,convert_to('fixture','UTF8'),repeat('a',64),'com.example.demo','1.0.0',ARRAY['demo.read'],ARRAY['https://module.example'],ARRAY[]::text[],1,true)",tenant,installation);
        await Exec(owner,"INSERT INTO platform.installation_schema_snapshots(tenant_id,installation_id,ordinal,uri,version,sha256,bytes) VALUES($1,$2,0,'https://module.example/a.json','1',encode(sha256(convert_to('{}','UTF8')),'hex'),convert_to('{}','UTF8'))",tenant,installation);
        await DatabaseRoleGrants.ApplyAsync(owner,db.ApplicationRole,default);
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        await Exec(app,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        var schemaHash=Convert.ToHexStringLower(SHA256.HashData("{}"u8)); var correlation=Guid.NewGuid();
        async Task<object?> Request(string subject,string[] scopes) => await Exec(app,
            "SELECT platform.request_installation_approval($1,'issuer',$2,3,repeat('a',64),$3,$4,$5,$6)",installation,subject,new[] { schemaHash },scopes,new[] { "https://module.example" },correlation);
        var id=Assert.IsType<Guid>(await Request("subject",["demo.read"]));
        Assert.Equal(id,await Request("subject",["demo.read"]));
        Assert.True(await Request("subject",["unrequested.scope"]) is null or DBNull);
        Assert.True(await Request("other",["demo.read"]) is null or DBNull);
        Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.installation_approval_requests WHERE tenant_id=$1 AND id=$2",tenant,id));
        var denied=await Assert.ThrowsAsync<PostgresException>(() => Exec(app,"SELECT count(*) FROM platform.installation_approval_requests"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.peek_installation_approval_request(uuid),platform.finish_installation_approval_request(uuid,uuid,text) TO {PostgresFixture.Quote(workerRole)}");
        await using var worker=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString);
        await worker.OpenAsync();
        Assert.Equal(id,await Exec(worker,"SELECT request_id FROM platform.peek_installation_approval_request($1)",tenant));
        Assert.Equal(false,await Exec(worker,"SELECT platform.finish_installation_approval_request($1,$2,'accepted')",tenant,id));
        Assert.Equal(true,await Exec(worker,"SELECT platform.finish_installation_approval_request($1,$2,'stale')",tenant,id));
        Assert.Equal("stale",await Exec(app,"SELECT result FROM platform.get_installation_approval_request($1,'issuer','subject')",id));
        await Exec(app,"SELECT set_config('crm.tenant_id',$1,false)",other.ToString());
        Assert.True(await Request("subject",["demo.read"]) is null or DBNull);
    }

    [Fact]
    public async Task Consent_intent_is_tenant_scoped_durable_and_rejects_direct_app_access()
    {
        await Exec(owner,"INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        var installation=(Guid)(await Exec(owner,"SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work))!;
        await Exec(owner,"UPDATE platform.installations SET phase='awaiting_egress_consent',revision=2 WHERE tenant_id=$1 AND id=$2",tenant,installation);
        await Exec(owner,"INSERT INTO platform.installation_manifest_snapshots(tenant_id,installation_id,manifest_bytes,manifest_hash,module_id,version,requested_scopes,requested_origins,schema_origins,trust_revision) VALUES($1,$2,convert_to('fixture','UTF8'),repeat('a',64),'com.example.demo','1.0.0',ARRAY[]::text[],ARRAY[]::text[],ARRAY['https://schema.example'],1)",tenant,installation);
        await DatabaseRoleGrants.ApplyAsync(owner,db.ApplicationRole,default);
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        await Exec(app,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        var correlation=Guid.NewGuid();
        async Task<object?> Request(string subject,string[] origins) => await Exec(app,
            "SELECT platform.request_installation_consent($1,'issuer',$2,2,repeat('a',64),$3,$4)",installation,subject,origins,correlation);
        var id=Assert.IsType<Guid>(await Request("subject",["https://schema.example"]));
        Assert.Equal(id,await Request("subject",["https://schema.example"]));
        Assert.True(await Request("subject",["https://other.example"]) is null or DBNull);
        Assert.True(await Request("other",["https://schema.example"]) is null or DBNull);
        Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.installation_consent_requests WHERE tenant_id=$1 AND id=$2",tenant,id));
        var denied=await Assert.ThrowsAsync<PostgresException>(() => Exec(app,"SELECT count(*) FROM platform.installation_consent_requests"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
        await Exec(owner,$"GRANT SELECT ON platform.installation_consent_requests TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await Exec(owner,$"REVOKE SELECT ON platform.installation_consent_requests FROM {PostgresFixture.Quote(db.ApplicationRole)}");
        await Exec(owner,"ALTER TABLE platform.installation_consent_requests NO FORCE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
        await Exec(owner,"ALTER TABLE platform.installation_consent_requests FORCE ROW LEVEL SECURITY");
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.peek_installation_consent_request(uuid),platform.finish_installation_consent_request(uuid,uuid,text) TO {PostgresFixture.Quote(workerRole)}");
        await using var worker=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString);
        await worker.OpenAsync();
        Assert.Equal(id,await Exec(worker,"SELECT request_id FROM platform.peek_installation_consent_request($1)",tenant));
        Assert.Equal(false,await Exec(worker,"SELECT platform.finish_installation_consent_request($1,$2,'accepted')",tenant,id));
        Assert.Equal(true,await Exec(worker,"SELECT platform.finish_installation_consent_request($1,$2,'stale')",tenant,id));
        Assert.Equal("stale",await Exec(app,"SELECT result FROM platform.get_installation_consent_request($1,'issuer','subject')",id));
        Assert.Null(await Exec(app,"SELECT result FROM platform.get_installation_consent_request($1,'issuer','other')",id));
        await Exec(app,"SELECT set_config('crm.tenant_id',$1,false)",other.ToString());
        Assert.True(await Request("subject",["https://schema.example"]) is null or DBNull);
    }

    [Fact]
    public async Task Consent_storage_requires_exact_revision_hash_origins_and_active_admin()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", "test-only-not-trust-evidence"u8.ToArray(), Guid.NewGuid(), 0L);
        var id = (Guid)(await Exec(owner, "SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2", tenant, work))!;
        await Exec(owner, "UPDATE platform.installations SET phase='awaiting_egress_consent',revision=2 WHERE tenant_id=$1 AND id=$2", tenant, id);
        await Exec(owner, "INSERT INTO platform.installation_manifest_snapshots(tenant_id,installation_id,manifest_bytes,manifest_hash,module_id,version,requested_scopes,requested_origins,schema_origins,trust_revision,sidecar_bytes,sidecar_hash,publisher_key_id,sidecar_url) VALUES($1,$2,convert_to('fixture','UTF8'),repeat('a',64),'com.example.demo','1.0.0',ARRAY['demo.read'],ARRAY['https://schema.example'],ARRAY['https://schema.example'],1,convert_to('fixture','UTF8'),encode(sha256(convert_to('fixture','UTF8')),'hex'),'fixture-key','https://module.example/manifest.json.sig.json')", tenant, id);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.store_installation_egress_consent(uuid,uuid,text,text,bigint,text,text[],uuid) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        async Task<object?> Consent(string subject, long revision, string hash, string[] origins) => await Exec(admin,
            "SELECT platform.store_installation_egress_consent($1,$2,'issuer',$3,$4,$5,$6,$7)", tenant,id,subject,revision,hash,origins,Guid.NewGuid());
        Assert.Equal("forbidden", await Consent("other",2,new string('a',64),["https://schema.example"]));
        Assert.Equal("stale", await Consent("subject",1,new string('a',64),["https://schema.example"]));
        Assert.Equal("conflict", await Consent("subject",2,new string('b',64),["https://schema.example"]));
        Assert.Equal("conflict", await Consent("subject",2,new string('a',64),["https://schema.example","https://evil.example"]));
        await Exec(owner, "CREATE FUNCTION audit.test_egress_audit_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.action='installation.egress_consent' THEN RAISE EXCEPTION 'injected'; END IF; RETURN NEW; END $$");
        await Exec(owner, "CREATE TRIGGER test_egress_audit_failure BEFORE INSERT ON audit.entries FOR EACH ROW EXECUTE FUNCTION audit.test_egress_audit_failure()");
        await Assert.ThrowsAsync<PostgresException>(() => Consent("subject",2,new string('a',64),["https://schema.example"]));
        Assert.Equal(0L, await Exec(owner, "SELECT count(*) FROM platform.installation_egress_consents WHERE tenant_id=$1", tenant));
        Assert.Equal("awaiting_egress_consent", await Exec(owner, "SELECT phase FROM platform.installations WHERE tenant_id=$1", tenant));
        await Exec(owner, "DROP TRIGGER test_egress_audit_failure ON audit.entries");
        await using var snapshot = new NpgsqlConnection(db.MigrationConnectionString); await snapshot.OpenAsync();
        await using var snapshotTx = await snapshot.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await Exec(snapshot, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        Assert.Equal(0L, await Exec(snapshot, "SELECT count(*) FROM platform.installation_egress_consents"));
        Assert.Equal("accepted", await Consent("subject",2,new string('a',64),["https://schema.example"]));
        Assert.Equal("stale", await Consent("subject",2,new string('a',64),["https://schema.example"]));
        Assert.Equal("fetching_schemas", await Exec(owner, "SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2", tenant,id));
        Assert.Equal(3L, await Exec(owner, "SELECT revision FROM platform.installations WHERE tenant_id=$1 AND id=$2", tenant,id));
        Assert.Equal(1L, await Exec(owner, "SELECT count(*) FROM platform.installation_egress_consents WHERE tenant_id=$1", tenant));
        Assert.Equal(1L, await Exec(owner, "SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.egress_consent'", tenant));
        var sql = context.GetService<IMigrator>().GenerateScript("20261128120000_InstallationEgressConsent", "20261128110000_InstallationManifestSummary", MigrationsSqlGenerationOptions.NoTransactions);
        await using var down = new NpgsqlCommand(sql, snapshot, snapshotTx);
        var stale = await Assert.ThrowsAsync<PostgresException>(() => down.ExecuteNonQueryAsync());
        Assert.Contains("read committed", stale.MessageText);
        await snapshotTx.RollbackAsync();
        var populated = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128110000_InstallationManifestSummary"));
        Assert.Contains("forward fix", populated.MessageText);
        Assert.Equal(1L, await Exec(owner, "SELECT count(*) FROM platform.installation_egress_consents WHERE tenant_id=$1", tenant));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("trust-revoked")]
    [InlineData("actor-revoked")]
    [InlineData("lease-expired")]
    [InlineData("commit-failure")]
    [InlineData("commit-unknown")]
    [InlineData("commit-cancel")]
    [InlineData("commit-cancel-inflight")]
    [InlineData("cycle-success")]
    [InlineData("cycle-trust-revoked")]
    [InlineData("cycle-lease-expired")]
    [InlineData("cycle-commit-unknown")]
    [InlineData("cycle-fair")]
    public async Task Bootstrap_worker_fetches_two_permitted_artifacts_then_rechecks_current_trust(string scenario)
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "../../../../Contract/fixtures/wave3-publisher");
        var body = await File.ReadAllBytesAsync(Path.Combine(fixture, "manifest.json"));
        var signature = await File.ReadAllBytesAsync(Path.Combine(fixture, "manifest.json.sig.json"));
        var key = PublicKey.Import(SignatureAlgorithm.Ed25519, await File.ReadAllBytesAsync(Path.Combine(fixture, "public.pem")), KeyBlobFormat.PkixPublicKeyText).Export(KeyBlobFormat.RawPublicKey);
        var address = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up).SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).First(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        using var tlsKey = RSA.Create(2048);
        var request = new CertificateRequest("CN=demo.example.net", tlsKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder(); names.AddDnsName("demo.example.net"); request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var builder = WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(address, 0, listen => listen.UseHttps(certificate)));
        await using var server = builder.Build();
        var targets = new List<string>(); Func<Task>? revoke = null; using var inflightCancellation = new CancellationTokenSource();
        server.Run(async http => { var target = http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget!; targets.Add(target); if (target.EndsWith(".sig.json", StringComparison.Ordinal) && revoke is not null) await revoke(); await http.Response.Body.WriteAsync(target.EndsWith(".sig.json", StringComparison.Ordinal) ? signature : body); });
        await server.StartAsync();
        var origin = new UriBuilder(server.Urls.Single()) { Host = "demo.example.net", Path = "" }.Uri.GetLeftPart(UriPartial.Authority);
        var source = origin + "/manifest.json";
        var trust = JsonSerializer.SerializeToUtf8Bytes(new { publishers = new[] { new { moduleId = "com.example.demo", keyId = "fixture-publisher-1", publicKey = Convert.ToBase64String(key), status = "active", allowedOrigins = new[] { "https://demo.example.net", origin } } }, namespaces = new[] { new { moduleId = "com.example.demo", prefix = "demo." } } });
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, "UPDATE platform.installations SET manifest_url=$2 WHERE tenant_id=$1", tenant, source);
        Guid firstTenant = default, secondTenant = default;
        if (scenario == "cycle-fair")
        {
            await Exec(owner, "SELECT platform.create_tenant_with_owner($1,'Second','issuer','subject','correlation')", other);
            await Exec(owner, "SELECT set_config('crm.tenant_id',$1,false)", other.ToString());
            var second = Guid.NewGuid();
            await Exec(owner, "INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id) VALUES($1,$2,$3,'issuer','subject',$4,decode(repeat('ab',32),'hex'),$5)", other, second, source, Guid.NewGuid(), Guid.NewGuid());
            await Exec(owner, "INSERT INTO platform.installation_work(tenant_id,id,installation_id) VALUES($1,$2,$3)", other, Guid.NewGuid(), second);
            await Exec(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
            firstTenant = (bool)(await Exec(owner, "SELECT $1::uuid < $2::uuid", tenant, other))! ? tenant : other;
            secondTenant = firstTenant == tenant ? other : tenant;
            await Exec(owner, "SELECT set_config('crm.tenant_id',$1,false)", firstTenant.ToString());
            await Exec(owner, "UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", firstTenant);
            await Exec(owner, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        }
        await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", trust, Guid.NewGuid(), 0L);
        if (scenario is "trust-revoked" or "cycle-trust-revoked")
            revoke = async () => { var revoked = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(trust).Replace("\"active\"", "\"revoked\"", StringComparison.Ordinal)); await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", revoked, Guid.NewGuid(), 1L); };
        if (scenario == "actor-revoked")
            revoke = async () => { await Exec(owner, "UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant); };
        if (scenario is "lease-expired" or "cycle-lease-expired")
            revoke = async () => { await Exec(owner, "UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2", tenant, work); };
        if (scenario == "commit-failure")
        {
            await Exec(owner, "CREATE FUNCTION platform.test_bootstrap_commit_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected'; END $$");
            await Exec(owner, "CREATE CONSTRAINT TRIGGER test_bootstrap_commit_failure AFTER INSERT ON platform.installation_manifest_snapshots DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION platform.test_bootstrap_commit_failure()");
        }
        if (scenario == "commit-cancel-inflight")
        {
            await Exec(owner, "CREATE FUNCTION platform.test_bootstrap_commit_wait() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_sleep(5); RETURN NEW; END $$");
            await Exec(owner, "CREATE CONSTRAINT TRIGGER test_bootstrap_commit_wait AFTER INSERT ON platform.installation_manifest_snapshots DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION platform.test_bootstrap_commit_wait()");
            revoke = () => { inflightCancellation.CancelAfter(TimeSpan.FromSeconds(1)); return Task.CompletedTask; };
        }
        var ranges = new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" }.Select(System.Net.IPNetwork.Parse);
        await Exec(owner, "SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)", new[] { origin }, ranges.Any(n => n.Contains(address)) ? new[] { address + "/32" } : Array.Empty<string>(), Guid.NewGuid(), 0L);
        if (scenario.StartsWith("cycle-", StringComparison.Ordinal)) await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        if (scenario.StartsWith("cycle-", StringComparison.Ordinal)) await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.get_installation_work_source(uuid,uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.bootstrap_sensitive_logging_safe(),platform.issue_installation_bootstrap_capability(uuid,uuid,bigint,text,text,uuid,bytea),platform.consume_installation_bootstrap_capability(uuid,uuid,uuid,bigint,text,text,uuid,bytea),platform.lock_installation_actor(uuid,uuid),platform.lock_installation_trust(),platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length='0'; ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length_on_error='0'");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = scenario.StartsWith("cycle-", StringComparison.Ordinal) ? 0L : (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        var originalCorrelation = (Guid)(await Exec(owner, "SELECT correlation_id FROM platform.installations WHERE tenant_id=$1", tenant))!;
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = workerRole, Password = workerPassword, Pooling = false }.ConnectionString;
        await using var capability = new BootstrapCapabilityClient(connectionString, (_, _) => Task.FromResult(new[] { address }));
        var fetch = new SafeFetchClient((_, _) => Task.FromResult(new[] { address }), certificate);
        var processingCorrelation = Guid.NewGuid();
        if (scenario.StartsWith("cycle-", StringComparison.Ordinal))
        {
            await using var cycleDb = NpgsqlDataSource.Create(connectionString);
            var log = new WorkerLog();
            Assert.NotNull(await InstallationWorkerCycle.RunPageAsync(cycleDb, null, 100, capability, fetch,
                log, default, TimeSpan.FromMilliseconds(50),
                scenario == "cycle-commit-unknown" ? () => throw new IOException("sensitive-test-value") : null));
            if (scenario == "cycle-commit-unknown") Assert.Contains(log.Messages, m => m.Contains("INSTALL_COMMIT_UNKNOWN"));
            Assert.DoesNotContain(log.Messages, m => m.Contains("sensitive-test-value"));
            if (scenario == "cycle-fair")
            {
                Assert.Equal(new[] { "/manifest.json", "/manifest.json.sig.json" }, targets);
                await Exec(owner, "SELECT set_config('crm.tenant_id',$1,false)", firstTenant.ToString());
                Assert.Equal("pending_manifest", await Exec(owner, "SELECT phase FROM platform.installations WHERE tenant_id=$1", firstTenant));
                await Exec(owner, "SELECT set_config('crm.tenant_id',$1,false)", secondTenant.ToString());
                Assert.Equal("fetching_schemas", await Exec(owner, "SELECT phase FROM platform.installations WHERE tenant_id=$1", secondTenant));
                return;
            }
        }
        else if (scenario == "trust-revoked")
        {
            var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationBootstrapProcessor.ProcessAsync(admin, capability, fetch, tenant, work, token, source, processingCorrelation, default));
            Assert.Equal("INSTALL_SIGNATURE_INVALID", error.Reason);
            Assert.Equal(processingCorrelation, error.CorrelationId);
            Assert.IsType<PublisherVerificationException>(error.InnerException);
        }
        else if (scenario is "actor-revoked" or "lease-expired")
        {
            var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationBootstrapProcessor.ProcessAsync(admin, capability, fetch, tenant, work, token, source, processingCorrelation, default));
            Assert.Equal("INSTALL_GUARD_REJECTED", error.Reason);
            Assert.Equal(processingCorrelation, error.CorrelationId);
        }
        else if (scenario == "commit-failure")
        {
            var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationBootstrapProcessor.ProcessAsync(admin, capability, fetch, tenant, work, token, source, processingCorrelation, default));
            Assert.Equal("INSTALL_COMMIT_UNKNOWN", error.Reason);
            Assert.Equal(processingCorrelation, error.CorrelationId);
        }
        else if (scenario == "commit-unknown")
        {
            var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationBootstrapProcessor.ProcessAsync(admin, capability, fetch, tenant, work, token, source, processingCorrelation, default, () => throw new IOException("simulated lost commit acknowledgement")));
            Assert.Equal("INSTALL_COMMIT_UNKNOWN", error.Reason);
            Assert.Equal(processingCorrelation, error.CorrelationId);
        }
        else if (scenario == "commit-cancel")
        {
            using var cancellation = new CancellationTokenSource();
            var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationBootstrapProcessor.ProcessAsync(admin, capability, fetch, tenant, work, token, source, processingCorrelation, cancellation.Token, () => { cancellation.Cancel(); throw new OperationCanceledException(cancellation.Token); }));
            Assert.Equal("INSTALL_COMMIT_UNKNOWN", error.Reason);
            Assert.Equal(processingCorrelation, error.CorrelationId);
        }
        else if (scenario == "commit-cancel-inflight")
        {
            var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationBootstrapProcessor.ProcessAsync(admin, capability, fetch, tenant, work, token, source, processingCorrelation, inflightCancellation.Token));
            Assert.Equal("INSTALL_COMMIT_UNKNOWN", error.Reason);
            Assert.Equal(processingCorrelation, error.CorrelationId);
        }
        else
            Assert.True(await InstallationBootstrapProcessor.ProcessAsync(admin, capability, fetch, tenant, work, token, source, Guid.NewGuid(), default));
        Assert.Equal(new[] { "/manifest.json", "/manifest.json.sig.json" }, targets);
        Assert.Equal(2L, await Exec(owner, "SELECT count(*) FROM platform.installation_bootstrap_permits WHERE tenant_id=$1 AND consumed_at IS NOT NULL", tenant));
        var committed = scenario is "success" or "cycle-success" or "cycle-commit-unknown" or "commit-unknown" or "commit-cancel";
        Assert.Equal(committed ? 1L : 0L, await Exec(owner, "SELECT count(*) FROM platform.installation_manifest_snapshots WHERE tenant_id=$1", tenant));
        Assert.Equal(committed ? "fetching_schemas" : scenario == "cycle-trust-revoked" ? "failed" : "pending_manifest", await Exec(owner, "SELECT phase FROM platform.installations WHERE tenant_id=$1", tenant));
        Assert.Equal(originalCorrelation, await Exec(owner, "SELECT correlation_id FROM platform.installations WHERE tenant_id=$1", tenant));
    }

    [Fact]
    public async Task Signed_adapter_verifies_current_trust_url_sidecar_and_rolls_back_atomically()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "../../../../Contract/fixtures/wave3-publisher");
        var body = await File.ReadAllBytesAsync(Path.Combine(fixture, "manifest.json"));
        var signature = await File.ReadAllBytesAsync(Path.Combine(fixture, "manifest.json.sig.json"));
        var key = PublicKey.Import(SignatureAlgorithm.Ed25519, await File.ReadAllBytesAsync(Path.Combine(fixture, "public.pem")), KeyBlobFormat.PkixPublicKeyText).Export(KeyBlobFormat.RawPublicKey);
        byte[] Snapshot(string status) => JsonSerializer.SerializeToUtf8Bytes(new { publishers = new[] { new { moduleId="com.example.demo", keyId="fixture-publisher-1", publicKey=Convert.ToBase64String(key), status, allowedOrigins=new[] { "https://demo.example.net" } } }, namespaces=new[] { new { moduleId="com.example.demo", prefix="demo." } } });
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, "UPDATE platform.installations SET manifest_url='https://demo.example.net/manifest.json' WHERE tenant_id=$1", tenant);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.lock_installation_actor(uuid,uuid),platform.lock_installation_trust(),platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", Snapshot("revoked"), Guid.NewGuid(), 0L);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        var manifest = new FetchResult([.. body], new Uri("https://demo.example.net/manifest.json"));
        var sidecar = new FetchResult([.. signature], new Uri("https://demo.example.net/manifest.json.sig.json"));
        await using (var tx = await admin.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<PublisherVerificationException>(() => InstallationSignedManifestStore.StoreAsync(admin, tx, tenant, work, token, manifest, sidecar, default));
            await tx.RollbackAsync();
        }
        await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", Snapshot("active"), Guid.NewGuid(), 1L);
        await Exec(owner, "UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        await using (var tx = await admin.BeginTransactionAsync())
        {
            Assert.False(await InstallationSignedManifestStore.StoreAsync(admin, tx, tenant, work, token, manifest, sidecar, default));
            await tx.RollbackAsync();
        }
        await Exec(owner, "UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        await using (var tx = await admin.BeginTransactionAsync())
        {
            var changed = manifest with { Bytes = [.. body, (byte)' '] };
            var failure = await Assert.ThrowsAsync<PublisherVerificationException>(() => InstallationSignedManifestStore.StoreAsync(admin, tx, tenant, work, token, changed, sidecar, default));
            Assert.Equal(PublisherFailure.InvalidSignature, failure.Reason);
            await tx.RollbackAsync();
        }
        await using (var tx = await admin.BeginTransactionAsync())
        {
            var wrong = sidecar with { FinalUri = new Uri("https://demo.example.net/other.sig.json") };
            await Assert.ThrowsAsync<PublisherVerificationException>(() => InstallationSignedManifestStore.StoreAsync(admin, tx, tenant, work, token, manifest, wrong, default));
            await tx.RollbackAsync();
        }
        await using (var tx = await admin.BeginTransactionAsync())
        {
            var wrongUrl = manifest with { FinalUri = new Uri("https://demo.example.net/other.json") };
            var matchingSidecar = sidecar with { FinalUri = new Uri("https://demo.example.net/other.json.sig.json") };
            Assert.False(await InstallationSignedManifestStore.StoreAsync(admin, tx, tenant, work, token, wrongUrl, matchingSidecar, default));
            await tx.RollbackAsync();
        }
        await using (var tx = await admin.BeginTransactionAsync())
        {
            Assert.True(await InstallationSignedManifestStore.StoreAsync(admin, tx, tenant, work, token, manifest, sidecar, default));
            await tx.RollbackAsync();
        }
        Assert.Equal(0L, await Exec(owner, "SELECT count(*) FROM platform.installation_manifest_snapshots"));
        await using (var tx = await admin.BeginTransactionAsync())
        {
            Assert.True(await InstallationSignedManifestStore.StoreAsync(admin, tx, tenant, work, token, manifest, sidecar, default));
            var revoke = Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", Snapshot("revoked"), Guid.NewGuid(), 2L);
            Assert.NotSame(revoke, await Task.WhenAny(revoke, Task.Delay(250)));
            await tx.CommitAsync();
            Assert.Equal(3L, await revoke.WaitAsync(TimeSpan.FromSeconds(4)));
        }
        Assert.Equal("fixture-publisher-1", await Exec(owner, "SELECT publisher_key_id FROM platform.installation_manifest_snapshots"));
        Assert.Equal(signature, (byte[])(await Exec(owner, "SELECT sidecar_bytes FROM platform.installation_manifest_snapshots"))!);
    }

    [Fact]
    public async Task Manifest_storage_requires_exact_requested_url_and_durable_sidecar_identity()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", "fixture"u8.ToArray(), Guid.NewGuid(), 0L);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        var bytes = "fixture-not-signature-proof"u8.ToArray();
        var sidecar = "signature-fixture"u8.ToArray();
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        async Task<object?> Store(string source, string sibling) => await Exec(admin,
            "SELECT platform.store_installation_signed_manifest($1,$2,$3,1::bigint,$4,'com.example.demo','1.0.0',$5,$6,$7,$8,$9,$10,$11,$12)",
            tenant, work, token, bytes, hash, Array.Empty<string>(), new[] { "https://module.example" }, Array.Empty<string>(), source, sidecar, "fixture-key", sibling);
        Assert.Equal(false, await Store("https://module.example/other.json", "https://module.example/other.json.sig.json"));
        Assert.Equal(false, await Store("https://module.example/manifest.json", "https://module.example/other.json.sig.json"));
        await using var snapshot = new NpgsqlConnection(db.MigrationConnectionString); await snapshot.OpenAsync();
        await using var snapshotTx = await snapshot.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await Exec(snapshot, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        Assert.Equal(0L, await Exec(snapshot, "SELECT count(*) FROM platform.installation_manifest_snapshots"));
        Assert.Equal(true, await Store("https://module.example/manifest.json", "https://module.example/manifest.json.sig.json"));
        Assert.Equal(sidecar, (byte[])(await Exec(owner, "SELECT sidecar_bytes FROM platform.installation_manifest_snapshots WHERE tenant_id=$1", tenant))!);
        Assert.Equal("fixture-key", await Exec(owner, "SELECT publisher_key_id FROM platform.installation_manifest_snapshots WHERE tenant_id=$1", tenant));
        Assert.Equal("https://module.example/manifest.json.sig.json", await Exec(owner, "SELECT sidecar_url FROM platform.installation_manifest_snapshots WHERE tenant_id=$1", tenant));
        var sql = context.GetService<IMigrator>().GenerateScript("20261128100000_InstallationSignedArtifacts", "20261128090000_InstallationManifestSnapshots", MigrationsSqlGenerationOptions.NoTransactions);
        await using var command = new NpgsqlCommand(sql, snapshot, snapshotTx);
        var stale = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Contains("read committed", stale.MessageText);
        await snapshotTx.RollbackAsync();
        var populated = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128090000_InstallationManifestSnapshots"));
        Assert.Contains("forward fix", populated.MessageText);
    }

    [Fact]
    public async Task Readiness_rejects_unforced_manifest_snapshot_rls()
    {
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
        await DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true);
        await using var transaction = await owner.BeginTransactionAsync();
        await Exec(owner, "SAVEPOINT readiness_probe");
        await Exec(owner, "ALTER TABLE platform.installation_manifest_snapshots NO FORCE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Exec(owner, "ROLLBACK TO SAVEPOINT readiness_probe");
        await Exec(owner, "DROP TABLE platform.installation_manifest_snapshots CASCADE");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Exec(owner, "ROLLBACK TO SAVEPOINT readiness_probe");
        await Exec(owner, "DROP FUNCTION platform.store_installation_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[])");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task Manifest_store_holds_actor_and_trust_locks_until_guarded_transaction_commits()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.store_installation_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[]) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", "fixture"u8.ToArray(), Guid.NewGuid(), 0L);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        var bytes = "fixture-not-signature-evidence"u8.ToArray();
        await using var guard = await admin.BeginTransactionAsync();
        Assert.Equal(true, await Exec(admin, "SELECT platform.store_installation_manifest($1,$2,$3,1::bigint,$4,'com.example.demo','1.0.0',$5,$6,$7,$8)", tenant, work, token, bytes,
            Convert.ToHexStringLower(SHA256.HashData(bytes)), Array.Empty<string>(), new[] { "https://module.example" }, Array.Empty<string>()));
        await using var revoker = new NpgsqlConnection(db.MigrationConnectionString); await revoker.OpenAsync();
        await Exec(revoker, "SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        var revokeActor = Exec(revoker, "UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        var revokeTrust = Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", "changed"u8.ToArray(), Guid.NewGuid(), 1L);
        Assert.NotSame(revokeActor, await Task.WhenAny(revokeActor, Task.Delay(250)));
        Assert.NotSame(revokeTrust, await Task.WhenAny(revokeTrust, Task.Delay(250)));
        await guard.CommitAsync();
        await revokeActor.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(2L, await revokeTrust.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.Equal("fetching_schemas", await Exec(owner, "SELECT phase FROM platform.installations WHERE tenant_id=$1", tenant));
    }

    [Fact]
    public async Task Readiness_rejects_app_manifest_snapshot_access_or_store_execution()
    {
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
        await Exec(owner, $"GRANT SELECT(manifest_bytes) ON platform.installation_manifest_snapshots TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Exec(owner, $"REVOKE SELECT(manifest_bytes) ON platform.installation_manifest_snapshots FROM {PostgresFixture.Quote(db.ApplicationRole)}");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.store_installation_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[]) TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
    }

    [Fact]
    public async Task Guarded_manifest_store_requires_current_actor_trust_and_lease_before_consent_state()
    {
        await Exec(owner, "INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.store_installation_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[]) TO {PostgresFixture.Quote(workerRole)}");
        Assert.Equal(1L, await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", "fixture"u8.ToArray(), Guid.NewGuid(), 0L));
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        var bytes = "fixture-not-a-signature-proof"u8.ToArray();
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        async Task<object?> Store(long trust, long claim) => await Exec(admin,
            "SELECT platform.store_installation_manifest($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)",
            tenant, work, claim, trust, bytes, "com.example.demo", "1.0.0", hash,
            new[] { "demo.action" }, new[] { "https://module.example", "https://schema.example" }, new[] { "https://schema.example" });
        Assert.Equal(false, await Store(1, token+1));
        Assert.Equal(2L, await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", "replacement"u8.ToArray(), Guid.NewGuid(), 1L));
        Assert.Equal(false, await Store(1, token));
        await Exec(owner, "UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        Assert.Equal(false, await Store(2, token));
        await Exec(owner, "UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'", tenant);
        Assert.Equal(false, await Exec(admin, "SELECT platform.store_installation_manifest($1,$2,$3,2::bigint,$4,'com.example.demo','1.0.0',$5,$6,$7,$8)", tenant, work, token, bytes, hash,
            Array.Empty<string>(), new[] { "https://module.example" }, new[] { "https://schema.example" }));
        await using var snapshot = new NpgsqlConnection(db.MigrationConnectionString); await snapshot.OpenAsync();
        await using var snapshotTx = await snapshot.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await Exec(snapshot, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        Assert.Equal(0L, await Exec(snapshot, "SELECT count(*) FROM platform.installation_manifest_snapshots"));
        Assert.Equal(true, await Store(2, token));
        Assert.Equal("awaiting_egress_consent", await Exec(owner, "SELECT phase FROM platform.installations WHERE tenant_id=$1", tenant));
        Assert.Equal(2L, await Exec(owner, "SELECT revision FROM platform.installations WHERE tenant_id=$1", tenant));
        Assert.Equal(1L, await Exec(owner, "SELECT count(*) FROM platform.installation_manifest_snapshots WHERE tenant_id=$1", tenant));
        Assert.Equal(false, await Store(2, token));
        var sql = context.GetService<IMigrator>().GenerateScript("20261128090000_InstallationManifestSnapshots", "20261128080000_InstallationTrustHead", MigrationsSqlGenerationOptions.NoTransactions);
        await using var down = new NpgsqlCommand(sql, snapshot, snapshotTx);
        var stale = await Assert.ThrowsAsync<PostgresException>(() => down.ExecuteNonQueryAsync());
        Assert.Contains("read committed", stale.MessageText);
        await snapshotTx.RollbackAsync();
        var populated = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128080000_InstallationTrustHead"));
        Assert.Contains("forward fix", populated.MessageText);
        Assert.Equal(1L, await Exec(owner, "SELECT count(*) FROM platform.installation_manifest_snapshots WHERE tenant_id=$1", tenant));
    }

    [Fact]
    public async Task Locked_trust_reader_rejects_wrong_connection_and_stale_snapshot_transaction()
    {
        await using (var tx = await admin.BeginTransactionAsync(IsolationLevel.RepeatableRead))
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => InstallationTrustHeadReader.ReadLockedAsync(admin, tx, default));
            Assert.Equal("INSTALL_TRUST_TRANSACTION_INVALID", error.Message);
        }
        await using (var tx = await admin.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => InstallationTrustHeadReader.ReadLockedAsync(owner, tx, default));
            Assert.Equal("INSTALL_TRUST_TRANSACTION_INVALID", error.Message);
        }
    }

    [Fact]
    public async Task Locked_trust_reader_rejects_absent_or_invalid_head_and_keeps_guard_until_commit()
    {
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.lock_installation_trust() TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        await using (var empty = await admin.BeginTransactionAsync())
        {
            var unavailable = await Assert.ThrowsAsync<InvalidOperationException>(() => InstallationTrustHeadReader.ReadLockedAsync(admin, empty, default));
            Assert.Equal("INSTALL_TRUST_UNAVAILABLE", unavailable.Message);
            await empty.RollbackAsync();
        }
        const string valid = "{\"publishers\":[],\"namespaces\":[]}";
        Assert.Equal(1L, await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", Encoding.UTF8.GetBytes(valid), Guid.NewGuid(), 0L));
        await using (var tx = await admin.BeginTransactionAsync())
        {
            var trust = await InstallationTrustHeadReader.ReadLockedAsync(admin, tx, default);
            Assert.Equal(1L, trust.Revision);
            Assert.Empty(trust.Entries);
            var replace = Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", "invalid"u8.ToArray(), Guid.NewGuid(), 1L);
            Assert.NotSame(replace, await Task.WhenAny(replace, Task.Delay(250)));
            await tx.CommitAsync();
            Assert.Equal(2L, await replace.WaitAsync(TimeSpan.FromSeconds(4)));
        }
        await using var malformed = await admin.BeginTransactionAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => InstallationTrustHeadReader.ReadLockedAsync(admin, malformed, default));
        await malformed.RollbackAsync();
    }

    [Fact]
    public async Task Trust_downgrade_rejects_stale_snapshot_and_preserves_history()
    {
        await using var snapshot = new NpgsqlConnection(db.MigrationConnectionString); await snapshot.OpenAsync();
        await using var tx = await snapshot.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        Assert.Equal(0L, await Exec(snapshot, "SELECT count(*) FROM platform.installation_trust_history"));
        Assert.Equal(1L, await Exec(owner, "SELECT platform.replace_installation_trust($1,$2,$3)", "fixture"u8.ToArray(), Guid.NewGuid(), 0L));
        var sql = context.GetService<IMigrator>().GenerateScript("20261128080000_InstallationTrustHead", "20261128070000_InstallationWorkerDiscovery", MigrationsSqlGenerationOptions.NoTransactions);
        await using var command = new NpgsqlCommand(sql, snapshot, tx);
        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Contains("read committed", error.MessageText);
        await tx.RollbackAsync();
        Assert.Equal(1L, await Exec(owner, "SELECT count(*) FROM platform.installation_trust_history"));
    }

    [Fact]
    public async Task Trust_head_update_serializes_with_transactional_guard_and_starts_unavailable()
    {
        var operatorRole = "operator_" + Guid.NewGuid().ToString("N");
        await Exec(admin, $"CREATE ROLE {PostgresFixture.Quote(operatorRole)} NOLOGIN NOSUPERUSER NOBYPASSRLS");
        await Exec(owner, $"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(operatorRole)}; GRANT EXECUTE ON FUNCTION platform.replace_installation_trust(bytea,uuid,bigint) TO {PostgresFixture.Quote(operatorRole)}; GRANT EXECUTE ON FUNCTION platform.lock_installation_trust() TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        Assert.Null(await Exec(admin, "SELECT revision FROM platform.lock_installation_trust()"));
        await using var publisher = new NpgsqlConnection(db.AdminConnectionString); await publisher.OpenAsync();
        await Exec(publisher, $"SET ROLE {PostgresFixture.Quote(operatorRole)}");
        Assert.Equal(1L, await Exec(publisher, "SELECT platform.replace_installation_trust($1,$2,$3)", "first"u8.ToArray(), Guid.NewGuid(), 0L));
        await using var guard = await admin.BeginTransactionAsync();
        Assert.Equal(1L, await Exec(admin, "SELECT revision FROM platform.lock_installation_trust()"));
        var replacement = Exec(publisher, "SELECT platform.replace_installation_trust($1,$2,$3)", "second"u8.ToArray(), Guid.NewGuid(), 1L);
        Assert.NotSame(replacement, await Task.WhenAny(replacement, Task.Delay(250)));
        await guard.CommitAsync();
        Assert.Equal(2L, await replacement.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.Equal(2L, await Exec(admin, "SELECT revision FROM platform.lock_installation_trust()"));
        var stale = await Assert.ThrowsAsync<PostgresException>(() => Exec(publisher, "SELECT platform.replace_installation_trust($1,$2,$3)", "third"u8.ToArray(), Guid.NewGuid(), 1L));
        Assert.Contains("revision conflict", stale.MessageText);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => Exec(publisher, "UPDATE platform.installation_trust_head SET revision=0"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        Assert.Equal(2L, await Exec(owner, "SELECT count(*) FROM platform.installation_trust_history"));
        await Exec(owner, "CREATE FUNCTION platform.test_trust_history_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected'; END $$");
        await Exec(owner, "CREATE TRIGGER test_trust_history_failure BEFORE INSERT ON platform.installation_trust_history FOR EACH ROW EXECUTE FUNCTION platform.test_trust_history_failure()");
        await Assert.ThrowsAsync<PostgresException>(() => Exec(publisher, "SELECT platform.replace_installation_trust($1,$2,$3)", "third"u8.ToArray(), Guid.NewGuid(), 2L));
        Assert.Equal(2L, await Exec(admin, "SELECT revision FROM platform.lock_installation_trust()"));
        Assert.Equal(2L, await Exec(owner, "SELECT count(*) FROM platform.installation_trust_history"));
        var downgrade = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128070000_InstallationWorkerDiscovery"));
        Assert.Contains("forward fix", downgrade.MessageText);
        Assert.Equal(2L, await Exec(owner, "SELECT count(*) FROM platform.installation_trust_history"));
    }

    [Fact]
    public async Task Application_readiness_rejects_trust_head_execution_grant()
    {
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.lock_installation_trust() TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
    }

    [Fact]
    public async Task Application_readiness_rejects_trust_head_direct_privileges()
    {
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
        await Exec(owner, $"GRANT UPDATE(snapshot) ON platform.installation_trust_head TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
    }

    [Fact]
    public async Task Discovery_is_bounded_cursor_paged_and_hides_tenant_details_from_worker()
    {
        await Exec(owner, "SELECT platform.create_tenant_with_owner($1,'Second','issuer','subject','correlation')", other);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.list_installation_work_tenants(uuid,integer) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var first = (Guid)(await Exec(admin, "SELECT tenant_id FROM platform.list_installation_work_tenants(NULL,1)"))!;
        var second = (Guid)(await Exec(admin, "SELECT tenant_id FROM platform.list_installation_work_tenants($1,1)", first))!;
        Assert.NotEqual(first, second);
        Assert.Equal(new[] { tenant, other }.Order(), new[] { first, second }.Order());
        Assert.Null(await Exec(admin, "SELECT tenant_id FROM platform.list_installation_work_tenants($1,1)", second));
        var invalid = await Assert.ThrowsAsync<PostgresException>(() => Exec(admin, "SELECT * FROM platform.list_installation_work_tenants(NULL,101)"));
        Assert.Contains("batch", invalid.MessageText);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => Exec(admin, "SELECT name FROM platform.tenants"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
    }

    [Fact]
    public async Task Failure_migration_downgrade_rejects_stale_snapshot_and_preserves_terminal_data()
    {
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.fail_installation_work(uuid,uuid,bigint,text) TO {PostgresFixture.Quote(workerRole)}");
        await using var snapshot = new NpgsqlConnection(db.MigrationConnectionString); await snapshot.OpenAsync();
        await using var transaction = await snapshot.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await Exec(snapshot, "SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        Assert.Equal(0L, await Exec(snapshot, "SELECT count(*) FROM platform.installations WHERE failure_reason IS NOT NULL"));
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        Assert.Equal(true, await Exec(admin, "SELECT platform.fail_installation_work($1,$2,$3,'INSTALL_SIGNATURE_INVALID')", tenant, work, token));
        var sql = context.GetService<IMigrator>().GenerateScript("20261128060000_InstallationWorkFailures", "20261128050000_InstallationWorkClaims", MigrationsSqlGenerationOptions.NoTransactions);
        await using var command = new NpgsqlCommand(sql, snapshot, transaction);
        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Contains("read committed", error.MessageText);
        await transaction.RollbackAsync();
        Assert.Equal("INSTALL_SIGNATURE_INVALID", await Exec(owner, "SELECT failure_reason FROM platform.installations WHERE tenant_id=$1", tenant));
        var blocked = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128050000_InstallationWorkClaims"));
        Assert.Contains("forward fix", blocked.MessageText);
        Assert.Equal("INSTALL_SIGNATURE_INVALID", await Exec(owner, "SELECT failure_reason FROM platform.installations WHERE tenant_id=$1", tenant));
    }

    [Fact]
    public async Task Permanent_failure_is_nonretryable_and_unknown_reason_is_rejected()
    {
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid),platform.fail_installation_work(uuid,uuid,bigint,text) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        Assert.Equal(false, await Exec(admin, "SELECT platform.fail_installation_work($1,$2,$3,'untrusted raw error')", tenant, work, token));
        Assert.Equal(true, await Exec(admin, "SELECT platform.fail_installation_work($1,$2,$3,'INSTALL_SIGNATURE_INVALID')", tenant, work, token));
        Assert.Equal("INSTALL_SIGNATURE_INVALID", await Exec(owner, "SELECT failure_reason FROM platform.installations WHERE tenant_id=$1", tenant));
        Assert.Equal(false, await Exec(owner, "SELECT failure_retryable FROM platform.installations WHERE tenant_id=$1", tenant));
    }

    [Fact]
    public async Task Expiration_after_24_hours_does_not_override_a_live_lease()
    {
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.expire_installation_work(uuid) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "UPDATE platform.installations SET created_at=clock_timestamp()-interval '25 hours' WHERE tenant_id=$1", tenant);
        await Exec(owner, "UPDATE platform.installation_work SET state='leased',attempt=1,claim_token=1,lease_until=clock_timestamp()+interval '60 seconds' WHERE tenant_id=$1", tenant);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        Assert.Equal(false, await Exec(admin, "SELECT platform.expire_installation_work($1)", tenant));
        await Exec(owner, "UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1", tenant);
        Assert.Equal(true, await Exec(admin, "SELECT platform.expire_installation_work($1)", tenant));
        Assert.Equal("INSTALL_RETRY_EXHAUSTED", await Exec(owner, "SELECT failure_reason FROM platform.installations WHERE tenant_id=$1", tenant));
    }

    [Fact]
    public async Task Expired_last_lease_is_durably_failed_without_stale_worker_effect()
    {
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.expire_installation_work(uuid),platform.fail_installation_work(uuid,uuid,bigint,text) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "UPDATE platform.installation_work SET state='leased',attempt=12,claim_token=12,lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2", tenant, work);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        Assert.Equal(true, await Exec(admin, "SELECT platform.expire_installation_work($1)", tenant));
        Assert.Equal(false, await Exec(admin, "SELECT platform.fail_installation_work($1,$2,12::bigint,'INSTALL_FETCH_TIMEOUT')", tenant, work));
        Assert.Equal("failed", await Exec(owner, "SELECT phase FROM platform.installations WHERE tenant_id=$1", tenant));
        Assert.Equal("INSTALL_RETRY_EXHAUSTED", await Exec(owner, "SELECT failure_reason FROM platform.installations WHERE tenant_id=$1", tenant));
        Assert.Equal(true, await Exec(owner, "SELECT failure_retryable FROM platform.installations WHERE tenant_id=$1", tenant));
    }

    [Fact]
    public async Task Transient_failures_retry_with_bounded_jitter_then_exhaustion_is_durable()
    {
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid), platform.fail_installation_work(uuid,uuid,bigint,text) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        Assert.Equal(false, await Exec(admin, "SELECT platform.fail_installation_work($1,$2,$3,'INSTALL_FETCH_TIMEOUT')", tenant, work, token + 1));
        Assert.Equal(true, await Exec(admin, "SELECT platform.fail_installation_work($1,$2,$3,'INSTALL_FETCH_TIMEOUT')", tenant, work, token));
        Assert.Equal("pending", await Exec(owner, "SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2", tenant, work));
        Assert.Equal(true, await Exec(owner, "SELECT next_attempt_at >= clock_timestamp()-interval '5 seconds' AND next_attempt_at <= clock_timestamp()+interval '1 second' FROM platform.installation_work WHERE tenant_id=$1 AND id=$2", tenant, work));
        await Exec(owner, "UPDATE platform.installation_work SET attempt=11,next_attempt_at=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2", tenant, work);
        var last = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        Assert.Equal(true, await Exec(admin, "SELECT platform.fail_installation_work($1,$2,$3,'INSTALL_FETCH_TIMEOUT')", tenant, work, last));
        Assert.Equal("failed", await Exec(owner, "SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2", tenant, work));
        Assert.Equal("failed", await Exec(owner, "SELECT phase FROM platform.installations WHERE tenant_id=$1", tenant));
        Assert.Equal("INSTALL_FETCH_TIMEOUT", await Exec(owner, "SELECT failure_reason FROM platform.installations WHERE tenant_id=$1", tenant));
        Assert.Equal(true, await Exec(owner, "SELECT failure_retryable FROM platform.installations WHERE tenant_id=$1", tenant));
        Assert.NotEqual(DBNull.Value, await Exec(owner, "SELECT correlation_id FROM platform.installations WHERE tenant_id=$1", tenant));
    }

    [Fact]
    public async Task Readiness_rejects_claim_function_overloads_granted_to_worker_or_public()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        await Exec(owner, "CREATE FUNCTION platform.claim_installation_work(text) RETURNS integer LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS 'SELECT 1'");
        await Exec(owner, "REVOKE ALL ON FUNCTION platform.claim_installation_work(text) FROM PUBLIC");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(text) TO {PostgresFixture.Quote(workerRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default));
        await Exec(owner, $"REVOKE EXECUTE ON FUNCTION platform.claim_installation_work(text) FROM {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "GRANT EXECUTE ON FUNCTION platform.claim_installation_work(text) TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default));
    }

    [Fact]
    public async Task Worker_role_rejects_any_inbound_set_membership()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        var otherLogin = "other_" + Guid.NewGuid().ToString("N");
        await Exec(admin, $"CREATE ROLE {PostgresFixture.Quote(otherLogin)} LOGIN NOSUPERUSER NOBYPASSRLS");
        await Exec(admin, $"GRANT {PostgresFixture.Quote(workerRole)} TO {PostgresFixture.Quote(otherLogin)} WITH INHERIT FALSE, SET TRUE");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default));
    }

    [Fact]
    public async Task Worker_process_refuses_partial_privileges_without_exposing_connection()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        var connection=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        using var process=StartWorkerProcess(connection,db.ApplicationRole);
        var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree:true); await process.WaitForExitAsync(); throw; }
        var output=await stdout; var error=await stderr;
        Assert.NotEqual(0,process.ExitCode); Assert.DoesNotContain(workerPassword,output); Assert.DoesNotContain(workerPassword,error);
        Assert.DoesNotContain(connection,output); Assert.DoesNotContain(connection,error);
        using var diagnostic=JsonDocument.Parse(error.Trim());
        Assert.Equal("INSTALL_WORKER_ROLE_UNSAFE",diagnostic.RootElement.GetProperty("reasonToken").GetString());
        Assert.True(Guid.TryParse(diagnostic.RootElement.GetProperty("correlationId").GetString(),out var correlation)); Assert.NotEqual(Guid.Empty,correlation);
        Assert.Equal("pending",await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
    }

    [Fact]
    public async Task Worker_process_claims_guarded_work_and_stops_on_sigterm()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        await GrantRuntimeFunctionsAsync();
        var connection=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        using var process=StartWorkerProcess(connection,db.ApplicationRole);
        var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            object? state=null;
            while (!process.HasExited && !timeout.IsCancellationRequested)
            {
                state=await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work);
                if (Equals(state,"leased")) break;
                await Task.Delay(50,timeout.Token);
            }
            Assert.Equal("leased",state); Assert.False(process.HasExited);
            var signal=new System.Diagnostics.ProcessStartInfo("kill") { UseShellExecute=false };
            signal.ArgumentList.Add("-TERM"); signal.ArgumentList.Add(process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var sender=System.Diagnostics.Process.Start(signal)!; await sender.WaitForExitAsync(timeout.Token); Assert.Equal(0,sender.ExitCode);
            await process.WaitForExitAsync(timeout.Token); Assert.Equal(0,process.ExitCode);
            var output=await stdout; var error=await stderr;
            Assert.DoesNotContain(workerPassword,output); Assert.DoesNotContain(workerPassword,error);
            Assert.DoesNotContain(connection,output); Assert.DoesNotContain(connection,error);
            using var diagnostic=JsonDocument.Parse(output.Trim());
            Assert.Equal("stopped",diagnostic.RootElement.GetProperty("status").GetString());
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree:true); await process.WaitForExitAsync(); }
        }
    }

    [Fact]
    public async Task Killed_worker_process_is_replaced_after_real_lease_expiry()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        await GrantRuntimeFunctionsAsync();
        var connection=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(100));
        using var first=StartWorkerProcess(connection,db.ApplicationRole);
        var firstOut=first.StandardOutput.ReadToEndAsync(); var firstErr=first.StandardError.ReadToEndAsync();
        System.Diagnostics.Process? second=null;
        try
        {
            long firstToken=0;
            while (!timeout.IsCancellationRequested && !first.HasExited)
            {
                var value=await Exec(owner,"SELECT claim_token FROM platform.installation_work WHERE tenant_id=$1 AND id=$2 AND state='leased'",tenant,work);
                if (value is long token && token>0) { firstToken=token; break; }
                await Task.Delay(50,timeout.Token);
            }
            Assert.True(firstToken>0);
            first.Kill(entireProcessTree:true); await first.WaitForExitAsync(timeout.Token);
            Assert.DoesNotContain(workerPassword,await firstOut); Assert.DoesNotContain(workerPassword,await firstErr);
            second=StartWorkerProcess(connection,db.ApplicationRole);
            var secondOut=second.StandardOutput.ReadToEndAsync(); var secondErr=second.StandardError.ReadToEndAsync();
            long replacement=0;
            while (!timeout.IsCancellationRequested && !second.HasExited)
            {
                replacement=(long)(await Exec(owner,"SELECT claim_token FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work))!;
                if (replacement>firstToken) break;
                await Task.Delay(100,timeout.Token);
            }
            Assert.True(replacement>firstToken);
            await using var worker=new NpgsqlConnection(connection); await worker.OpenAsync(timeout.Token);
            Assert.Equal(false,await Exec(worker,"SELECT platform.heartbeat_installation_work($1,$2,$3)",tenant,work,firstToken));
            second.Kill(entireProcessTree:true); await second.WaitForExitAsync(timeout.Token);
            Assert.DoesNotContain(workerPassword,await secondOut); Assert.DoesNotContain(workerPassword,await secondErr);
        }
        finally
        {
            if (!first.HasExited) { first.Kill(entireProcessTree:true); await first.WaitForExitAsync(); }
            if (second is not null) { if (!second.HasExited) { second.Kill(entireProcessTree:true); await second.WaitForExitAsync(); } second.Dispose(); }
        }
    }

    [Fact]
    public async Task Worker_process_accepts_a_private_connection_file_without_environment_secret()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        await DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default);
        var connection=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        var path=Path.Combine(Path.GetTempPath(),"crm-worker-"+Guid.NewGuid().ToString("N"));
        try
        {
            await using (var file=new FileStream(path,new FileStreamOptions { Mode=FileMode.CreateNew,Access=FileAccess.Write,UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite }))
            await using (var writer=new StreamWriter(file)) await writer.WriteAsync(connection);
            using var process=StartWorkerProcess("",db.ApplicationRole,path);
            var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                object? state=null;
                while (!process.HasExited && !timeout.IsCancellationRequested)
                {
                    state=await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work);
                    if (Equals(state,"leased")) break;
                    await Task.Delay(50,timeout.Token);
                }
                Assert.Equal("leased",state);
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree:true); await process.WaitForExitAsync(); }
                Assert.DoesNotContain(workerPassword,await stdout); Assert.DoesNotContain(workerPassword,await stderr);
            }
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("public")]
    [InlineData("symlink")]
    [InlineData("missing")]
    [InlineData("conflict")]
    [InlineData("empty")]
    [InlineData("multiline")]
    [InlineData("oversized")]
    public async Task Worker_connection_file_rejects_unsafe_configuration(string scenario)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var path=Path.Combine(Path.GetTempPath(),"crm-worker-"+Guid.NewGuid().ToString("N"));
        var link=path+"-link";
        var sentinel=Guid.NewGuid().ToString("N");
        try
        {
            await using (var file=new FileStream(path,new FileStreamOptions { Mode=FileMode.CreateNew,Access=FileAccess.Write,UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite }))
            await using (var writer=new StreamWriter(file))
                await writer.WriteAsync(scenario switch { "empty" => "", "multiline" => sentinel+"\n", "oversized" => new string('x',4097), _ => sentinel });
            if (scenario=="public") File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.OtherRead);
            if (scenario=="symlink") File.CreateSymbolicLink(link,path);
            if (scenario=="missing") File.Delete(path);
            using var process=StartWorkerProcess(scenario=="conflict" ? sentinel : "",db.ApplicationRole,scenario=="symlink" ? link : path);
            var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(timeout.Token); }
            finally { if (!process.HasExited) { process.Kill(entireProcessTree:true); await process.WaitForExitAsync(); } }
            Assert.NotEqual(0,process.ExitCode);
            var output=await stdout; var error=await stderr;
            Assert.DoesNotContain(sentinel,output); Assert.DoesNotContain(sentinel,error);
            using var diagnostic=JsonDocument.Parse(error.Trim());
            Assert.Equal("INSTALL_WORKER_CONFIGURATION_INVALID",diagnostic.RootElement.GetProperty("reasonToken").GetString());
            Assert.True(Guid.TryParse(diagnostic.RootElement.GetProperty("correlationId").GetString(),out var correlation));
            Assert.NotEqual(Guid.Empty,correlation);
        }
        finally { File.Delete(link); File.Delete(path); }
    }

    private static System.Diagnostics.Process StartWorkerProcess(string connection,string applicationRole,string? connectionFile=null,string? certificateFile=null)
    {
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        if (root is null) throw new InvalidOperationException("worker test root unavailable");
        var start=new System.Diagnostics.ProcessStartInfo("dotnet") { WorkingDirectory=root.FullName,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
#if DEBUG
        const string configuration="Debug";
#else
        const string configuration="Release";
#endif
        start.ArgumentList.Add(Path.Combine(root.FullName,"src/Platform.InstallationWorker/bin",configuration,"net10.0/Platform.InstallationWorker.dll"));
        start.Environment["ConnectionStrings__InstallationWorker"]=connection;
        if (connectionFile is not null) start.Environment["InstallationWorker__ConnectionFile"]=connectionFile;
        if (certificateFile is not null) start.Environment["SSL_CERT_FILE"]=certificateFile;
        start.Environment["Database__ApplicationRole"]=applicationRole;
        return System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("worker test process unavailable");
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("trust-revoked")]
    [InlineData("membership-revoked")]
    [InlineData("concurrent")]
    [InlineData("begin-unknown")]
    [InlineData("provision")]
    [InlineData("combined-preparation")]
    [InlineData("multi-origin-preparation")]
    [InlineData("worker-preparation")]
    [InlineData("bound-module-preparation")]
    [InlineData("bound-module-no-actions")]
    [InlineData("cancel-vault-write")]
    [InlineData("cancel-fair-effects")]
    [InlineData("generation-vault-pin")]
    [InlineData("legacy-generation-vault-pin")]
    [InlineData("legacy-missing-generation-vault-pin")]
    [InlineData("cancel-client-create")]
    [InlineData("write-missing")]
    [InlineData("ssh-delivery-remount")]
    [InlineData("ssh-delivery")]
    [InlineData("ssh-receiver-preflight")]
    [InlineData("write-recover")]
    [InlineData("write-revoked")]
    [InlineData("retire")]
    [InlineData("retire-unavailable")]
    [InlineData("retire-commit-unknown")]
    [InlineData("retire-audit-failure")]
    [InlineData("activation-permit")]
    [InlineData("activation-permit-policy-changed")]
    [InlineData("activation-permit-trust-revoked")]
    [InlineData("activation-permit-delivery-missing")]
    [InlineData("activation-permit-expired")]
    [InlineData("activation-connector")]
    [InlineData("activation-connector-commit-unknown")]
    [InlineData("activation-connector-real-unknown")]
    [InlineData("activation-http")]
    [InlineData("activation-http-redirect")]
    [InlineData("activation-http-invalid")]
    [InlineData("activation-http-duplicate-type")]
    [InlineData("activation-http-oversized")]
    [InlineData("activation-http-untrusted")]
    [InlineData("activation-http-health-invalid")]
    [InlineData("activation-delivery")]
    [InlineData("activation-delivery-audit-failure")]
    [InlineData("activation-delivery-commit-unknown")]
    [InlineData("activation-delivery-revoked")]
    [InlineData("paired-vault-runtime")]
    [InlineData("activation-preflight")]
    [InlineData("activation-preflight-policy")]
    [InlineData("activation-preflight-revoked")]
    [InlineData("activation-preflight-retired")]
    [InlineData("activation-preflight-health-expired")]
    [InlineData("activation-preflight-health-invalid")]
    public async Task Operator_configured_worker_fetches_and_approves_signed_manifest_over_real_https(string scenario)
    {
        var pairedReplay=scenario=="paired-vault-runtime";
        if (pairedReplay) scenario="activation-preflight";
        var remountDuringReceipt=scenario=="ssh-delivery-remount";
        var receiverPreflight=scenario=="ssh-receiver-preflight";
        var sshDelivery=remountDuringReceipt || receiverPreflight || scenario=="ssh-delivery";
        if (sshDelivery) scenario="write-recover";
        var cancelDuring=scenario is "cancel-vault-write" or "cancel-client-create" or "cancel-fair-effects" or "generation-vault-pin" or "legacy-generation-vault-pin" or "legacy-missing-generation-vault-pin" ? scenario : null;
        if (cancelDuring=="legacy-generation-vault-pin") await context.GetService<IMigrator>().MigrateAsync("20261130900000_PinPreparationVault");
        if (cancelDuring=="legacy-missing-generation-vault-pin") await context.GetService<IMigrator>().MigrateAsync("20261130890000_PreparationRetirementReceipts");
        if (cancelDuring is not null) scenario="bound-module-preparation";
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var fixture=Path.Combine(AppContext.BaseDirectory,"../../../../Contract/fixtures/wave3-publisher");
        var template=await File.ReadAllTextAsync(Path.Combine(fixture,"manifest.json"));
        using var signingKey=Key.Create(SignatureAlgorithm.Ed25519);
        var key=signingKey.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        byte[] body=[],signature=[]; byte[]? challengeResponse=null,challengeRequest=null,challengeKey=null,gateIntrospection=null,gateJwks=null;
        KeycloakGateFixture? liveIssuer=null;
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root);
        var schemas=new Dictionary<string,byte[]>();
        foreach (var file in new[] { "demo-event.schema.json","demo-echo-input.schema.json","demo-echo-output.schema.json","demo-panel.schema.json" })
            schemas["/schemas/"+file]=await File.ReadAllBytesAsync(Path.Combine(root.FullName,"docs/contracts",file));
        var ranges=new[] { "10.0.0.0/8","172.16.0.0/12","192.168.0.0/16" }.Select(System.Net.IPNetwork.Parse).ToArray();
        var address=NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus==OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .First(a => a.AddressFamily==AddressFamily.InterNetwork && ranges.Any(range => range.Contains(a)));
        using var tlsKey=RSA.Create(2048);
        var request=new CertificateRequest("CN=fixture-worker",tlsKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var names=new SubjectAlternativeNameBuilder(); names.AddIpAddress(address); names.AddIpAddress(IPAddress.Loopback); request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|X509KeyUsageFlags.KeyCertSign,true));
        using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(address,0,listen => listen.UseHttps(certificate)));
        await using var server=builder.Build();
        var requests=new ConcurrentQueue<string>();
        server.Run(async http =>
        {
            var path=http.Request.Path.Value!; requests.Enqueue(path);
            if (path=="/introspect" && http.Request.Method=="POST" && liveIssuer is not null)
            {
                using var buffer=new MemoryStream(); await http.Request.Body.CopyToAsync(buffer);
                var proxyPayload=buffer.ToArray();
                try
                {
                    using var upstream=await liveIssuer.IntrospectAsync(proxyPayload,http.Request.Headers.Authorization.ToString(),http.RequestAborted);
                    http.Response.StatusCode=(int)upstream.StatusCode; http.Response.ContentType=upstream.Content.Headers.ContentType?.ToString() ?? "application/json";
                    await upstream.Content.CopyToAsync(http.Response.Body,http.RequestAborted);
                }
                finally { CryptographicOperations.ZeroMemory(proxyPayload); }
                return;
            }
            if (path=="/introspect" && http.Request.Method=="POST" && gateIntrospection is not null)
            { http.Response.ContentType="application/json"; await http.Response.Body.WriteAsync(gateIntrospection); return; }
            if (path=="/jwks" && http.Request.Method=="GET" && gateJwks is not null)
            { http.Response.ContentType="application/json"; await http.Response.Body.WriteAsync(gateJwks); return; }
            if (path=="/.well-known/crm-installation-challenge" && http.Request.Method=="POST" && (challengeResponse is not null || challengeKey is not null))
            {
                using var buffer=new MemoryStream(); await http.Request.Body.CopyToAsync(buffer); challengeRequest=buffer.ToArray();
                if (challengeKey is not null)
                {
                    using var parsed=JsonDocument.Parse(challengeRequest); var rootElement=parsed.RootElement;
                    var challengeId=rootElement.GetProperty("challengeId").GetString()!; var installationId=rootElement.GetProperty("installationId").GetString()!;
                    var manifestHash=rootElement.GetProperty("manifestHash").GetString()!; var sourcePath=rootElement.GetProperty("source").GetString()!;
                    var nonceValue=rootElement.GetProperty("nonce").GetString()!; var expiry=rootElement.GetProperty("expiresAt").GetInt64();
                    var frame=$"crm-install-challenge-v1\nPOST\n/.well-known/crm-installation-challenge\n{challengeId}\n{installationId}\n{manifestHash}\n{sourcePath}\n{nonceValue}\n{expiry}\n";
                    challengeResponse=JsonSerializer.SerializeToUtf8Bytes(new { challengeId,installationId,manifestHash,source=sourcePath,nonce=nonceValue,expiresAt=expiry,signature=Base64Url.EncodeToString(HMACSHA256.HashData(challengeKey,Encoding.ASCII.GetBytes(frame))) });
                }
                if (scenario=="activation-http-redirect") { http.Response.StatusCode=302; http.Response.Headers.Location="/redirected"; return; }
                http.Response.ContentType=scenario=="activation-http-invalid" ? "text/plain" : "application/json";
                if (scenario=="activation-http-duplicate-type") http.Response.Headers.Append("Content-Type","text/plain");
                await http.Response.Body.WriteAsync(scenario=="activation-http-oversized" ? new byte[4097] : challengeResponse); return;
            }
            if (path=="/health" && http.Request.Method=="GET")
            { http.Response.ContentType="application/json"; await http.Response.Body.WriteAsync(scenario is "activation-http-health-invalid" or "activation-preflight-health-invalid" ? "{\"status\":\"bad\"}"u8.ToArray() : "{\"status\":\"ok\"}"u8.ToArray()); return; }
            var payload=path switch { "/manifest.json" => body, "/manifest.json.sig.json" => signature, _ => schemas.GetValueOrDefault(path) };
            if (payload is null) { http.Response.StatusCode=404; return; }
            await http.Response.Body.WriteAsync(payload);
        });
        await server.StartAsync();
        var origin=new Uri(server.Urls.Single()).GetLeftPart(UriPartial.Authority);
        var signedHealthPath="/receiver-probe/"+Guid.NewGuid().ToString("N");
        const string secondOrigin="https://actions.example.net";
        var allowedOrigins=scenario is "multi-origin-preparation" or "bound-module-preparation" ? new[] { origin,secondOrigin } : new[] { origin };
        body=Encoding.UTF8.GetBytes(template.Replace("https://demo.example.net",origin,StringComparison.Ordinal));
        if (receiverPreflight || (scenario=="bound-module-preparation" && cancelDuring is null))
        {
            var manifest=JsonNode.Parse(body)!;
            manifest["healthUrl"]=origin+signedHealthPath;
            body=JsonSerializer.SerializeToUtf8Bytes(manifest);
        }
        if (scenario is "multi-origin-preparation" or "bound-module-preparation")
        {
            var manifest=JsonNode.Parse(body)!; var extra=manifest["actions"]![0]!.DeepClone();
            if (scenario=="bound-module-preparation" && cancelDuring is null) extra["requiredScopes"]=new JsonArray("demo.panel.read");
            extra["id"]="demo.echo2.v1"; extra["endpoint"]=secondOrigin+"/api/v1/actions/echo"; manifest["actions"]!.AsArray().Add(extra);
            body=Encoding.UTF8.GetBytes(manifest.ToJsonString());
        }
        signature=JsonSerializer.SerializeToUtf8Bytes(new { algorithm="Ed25519",keyId="fixture-publisher-1",signature=Base64Url.EncodeToString(SignatureAlgorithm.Ed25519.Sign(signingKey,body)) });
        var trust=new { publishers=new[] { new { moduleId="com.example.demo",keyId="fixture-publisher-1",publicKey=Convert.ToBase64String(key),status="active",allowedOrigins } }, namespaces=new[] { new { moduleId="com.example.demo",prefix="demo." } } };
        var directory=Path.Combine(Path.GetTempPath(),"crm-worker-https-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var policy=Path.Combine(directory,"policy.json"); var ca=Path.Combine(directory,"ca.pem"); var connectionFile=Path.Combine(directory,"worker");
        try
        {
            await File.WriteAllTextAsync(policy,JsonSerializer.Serialize(new { trust,allowedOrigins,privateNetworks=new[] { address+"/32" },expectedTrustRevision=0,expectedEgressRevision=0 }));
            await File.WriteAllTextAsync(ca,certificate.ExportCertificatePem());
            var workerConnection=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
            await using (var file=new FileStream(connectionFile,new FileStreamOptions { Mode=FileMode.CreateNew,Access=FileAccess.Write,UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite }))
            await using (var writer=new StreamWriter(file)) await writer.WriteAsync(workerConnection);
            await Exec(admin,$"ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length='0'; ALTER ROLE {PostgresFixture.Quote(workerRole)} SET log_parameter_max_length_on_error='0'");
            await Exec(owner,"INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES('issuer','subject','active','fixture')");
            await Exec(owner,"UPDATE platform.installations SET manifest_url=$2 WHERE tenant_id=$1",tenant,origin+"/manifest.json");
            var grant=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--installation-worker-role",workerRole]);
            Assert.Equal(0,grant.ExitCode);
            var update=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--installation-policy",policy]);
            Assert.Equal(0,update.ExitCode);
            await using (var check=new NpgsqlConnection(workerConnection))
            {
                await check.OpenAsync();
                Assert.Equal(true,await Exec(check,"SELECT platform.bootstrap_sensitive_logging_safe() AND current_setting('fsync')='on' AND current_setting('full_page_writes')='on'"));
            }
            using var process=StartWorkerProcess("",db.ApplicationRole,connectionFile,ca);
            var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try
            {
                object? phase=null;
                while (!process.HasExited && !timeout.IsCancellationRequested)
                {
                    phase=await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1",tenant);
                    if (Equals(phase,"pending_approval") || Equals(phase,"failed")) break;
                    await Task.Delay(100,timeout.Token);
                }
                var reason=await Exec(owner,"SELECT failure_reason FROM platform.installations WHERE tenant_id=$1",tenant);
                Assert.True(Equals(phase,"pending_approval"),$"phase={phase}; reason={reason}; requests={requests.Count}");
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(body)),await Exec(owner,"SELECT manifest_hash FROM platform.installation_manifest_snapshots WHERE tenant_id=$1",tenant));
                Assert.Equal(4L,await Exec(owner,"SELECT count(*) FROM platform.installation_schema_snapshots WHERE tenant_id=$1",tenant));
                Assert.Equal(6,requests.Count);
                var installation=(Guid)(await Exec(owner,"SELECT installation_id FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work))!;
                var revision=(long)(await Exec(owner,"SELECT revision FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation))!;
                var schemaHashes=(string[])(await Exec(owner,"SELECT array_agg(DISTINCT sha256) FROM platform.installation_schema_snapshots WHERE tenant_id=$1 AND installation_id=$2",tenant,installation))!;
                await DatabaseRoleGrants.ApplyAsync(owner,db.ApplicationRole,default);
                if (scenario!="valid") { process.Kill(entireProcessTree:true); await process.WaitForExitAsync(timeout.Token); }
                await using var app=new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
                await Exec(app,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
                var approval=Assert.IsType<Guid>(await Exec(app,"SELECT platform.request_installation_approval($1,'issuer','subject',$2,$3,$4,$5,$6,$7)",installation,revision,Convert.ToHexStringLower(SHA256.HashData(body)),schemaHashes,scenario=="bound-module-preparation" && cancelDuring is null ? new[] { "demo.actions.invoke","demo.panel.read" } : scenario is "activation-preflight" or "combined-preparation" or "multi-origin-preparation" or "worker-preparation" or "bound-module-preparation" ? new[] { "demo.actions.invoke" } : Array.Empty<string>(),scenario is "multi-origin-preparation" or "bound-module-preparation" ? new[] { secondOrigin } : Array.Empty<string>(),Guid.NewGuid()));
                if (scenario=="trust-revoked")
                {
                    var revoked=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(trust).Replace("\"active\"","\"revoked\"",StringComparison.Ordinal));
                    await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",revoked,Guid.NewGuid(),1L);
                }
                if (scenario=="membership-revoked") await Exec(owner,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                if (scenario!="valid")
                {
                    await using var first=new NpgsqlConnection(workerConnection); await first.OpenAsync();
                    if (scenario=="concurrent")
                    {
                        await using var second=new NpgsqlConnection(workerConnection); await second.OpenAsync();
                        async Task<bool> Apply(NpgsqlConnection connection)
                        {
                            try { return await InstallationConsentWorker.ProcessApprovalOneAsync(connection,tenant,timeout.Token); }
                            catch (BootstrapProcessingException error) when (error.Reason=="INSTALL_GUARD_REJECTED") { return false; }
                        }
                        var outcomes=await Task.WhenAll(Apply(first),Apply(second)); Assert.Single(outcomes.Where(outcome => outcome));
                    }
                    else Assert.True(await InstallationConsentWorker.ProcessApprovalOneAsync(first,tenant,timeout.Token));
                }
                object? result=null;
                var expected=scenario switch { "trust-revoked" => "trust_changed", "membership-revoked" => "not_found", _ => "accepted" };
                while (!process.HasExited && !timeout.IsCancellationRequested)
                {
                    result=await Exec(owner,"SELECT result FROM platform.installation_approval_requests WHERE tenant_id=$1 AND id=$2",tenant,approval);
                    if (Equals(result,expected)) break;
                    await Task.Delay(100,timeout.Token);
                }
                if (scenario!="valid") result=await Exec(owner,"SELECT result FROM platform.installation_approval_requests WHERE tenant_id=$1 AND id=$2",tenant,approval);
                Assert.Equal(expected,result);
                Assert.Equal(scenario is "valid" or "concurrent" or "begin-unknown" or "provision" or "combined-preparation" or "multi-origin-preparation" or "worker-preparation" or "bound-module-preparation" or "bound-module-no-actions" or "write-missing" or "write-recover" or "write-revoked" or "retire" or "retire-unavailable" or "retire-commit-unknown" or "retire-audit-failure" or "activation-permit" or "activation-permit-policy-changed" or "activation-permit-trust-revoked" or "activation-permit-delivery-missing" or "activation-permit-expired" or "activation-connector" or "activation-connector-commit-unknown" or "activation-connector-real-unknown" or "activation-http" or "activation-http-redirect" or "activation-http-invalid" or "activation-http-duplicate-type" or "activation-http-oversized" or "activation-http-untrusted" or "activation-http-health-invalid" or "activation-delivery" or "activation-delivery-audit-failure" or "activation-delivery-commit-unknown" or "activation-delivery-revoked" or "activation-preflight" or "activation-preflight-policy" or "activation-preflight-revoked" or "activation-preflight-retired" or "activation-preflight-health-expired" or "activation-preflight-health-invalid" ? "activating" : "pending_approval",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
                Assert.Equal(scenario is "valid" or "concurrent" or "begin-unknown" or "provision" or "combined-preparation" or "multi-origin-preparation" or "worker-preparation" or "bound-module-preparation" or "bound-module-no-actions" or "write-missing" or "write-recover" or "write-revoked" or "retire" or "retire-unavailable" or "retire-commit-unknown" or "retire-audit-failure" or "activation-permit" or "activation-permit-policy-changed" or "activation-permit-trust-revoked" or "activation-permit-delivery-missing" or "activation-permit-expired" or "activation-connector" or "activation-connector-commit-unknown" or "activation-connector-real-unknown" or "activation-http" or "activation-http-redirect" or "activation-http-invalid" or "activation-http-duplicate-type" or "activation-http-oversized" or "activation-http-untrusted" or "activation-http-health-invalid" or "activation-delivery" or "activation-delivery-audit-failure" or "activation-delivery-commit-unknown" or "activation-delivery-revoked" or "activation-preflight" or "activation-preflight-policy" or "activation-preflight-revoked" or "activation-preflight-retired" or "activation-preflight-health-expired" or "activation-preflight-health-invalid" ? 1L : 0L,await Exec(owner,"SELECT count(*) FROM platform.installation_approvals WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
                if (scenario is "valid" or "begin-unknown" or "provision" or "combined-preparation" or "multi-origin-preparation" or "worker-preparation" or "bound-module-preparation" or "bound-module-no-actions" or "write-missing" or "write-recover" or "write-revoked" or "retire" or "retire-unavailable" or "retire-commit-unknown" or "retire-audit-failure" or "activation-permit" or "activation-permit-policy-changed" or "activation-permit-trust-revoked" or "activation-permit-delivery-missing" or "activation-permit-expired" or "activation-connector" or "activation-connector-commit-unknown" or "activation-connector-real-unknown" or "activation-http" or "activation-http-redirect" or "activation-http-invalid" or "activation-http-duplicate-type" or "activation-http-oversized" or "activation-http-untrusted" or "activation-http-health-invalid" or "activation-delivery" or "activation-delivery-audit-failure" or "activation-delivery-commit-unknown" or "activation-delivery-revoked" or "activation-preflight" or "activation-preflight-policy" or "activation-preflight-revoked" or "activation-preflight-retired" or "activation-preflight-health-expired" or "activation-preflight-health-invalid")
                {
                    var activationToken=(long)(await Exec(owner,"SELECT claim_token FROM platform.claim_installation_activation_work($1)",tenant))!;
                    var correlation=Guid.NewGuid();
                    var prepared=await InstallationCredentialIntentStore.PrepareAsync(owner,tenant,installation,work,activationToken,"issuer","subject",correlation,default);
                    Assert.NotNull(prepared);
                    var again=await InstallationCredentialIntentStore.PrepareAsync(owner,tenant,installation,work,activationToken,"issuer","subject",Guid.NewGuid(),default);
                    Assert.Equal(prepared,again);
                    var operation=prepared!.OperationId; var generation=prepared.GenerationId; var fingerprint=prepared.Fingerprint;
                    var options=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString) { SslMode=SslMode.Disable,Pooling=false };
                    await using (var proxy=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port))
                    {
                        options.Host="127.0.0.1"; options.Port=proxy.Port;
                        await using var uncertain=new NpgsqlConnection(options.ConnectionString); await uncertain.OpenAsync();
                        var uncertainCorrelation=Guid.NewGuid(); proxy.DropNextCommitAcknowledgement();
                        var error=await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationCredentialIntentStore.PrepareAsync(uncertain,tenant,installation,work,activationToken,"issuer","subject",uncertainCorrelation,default));
                        Assert.Equal("INSTALL_COMMIT_UNKNOWN",error.Reason); Assert.Equal(uncertainCorrelation,error.CorrelationId); Assert.True(proxy.DroppedCommit);
                    }
                    Assert.Equal(prepared,await InstallationCredentialIntentStore.PrepareAsync(owner,tenant,installation,work,activationToken,"issuer","subject",Guid.NewGuid(),default));
                    async Task<object?> CreateIntent() => await Exec(owner,"SELECT platform.create_installation_credential_intent($1,$2,$3,$4,'issuer','subject',$5,$6,$7,$8)",tenant,installation,work,activationToken,operation,generation,fingerprint,correlation);
                    Assert.Equal(true,await CreateIntent());
                    Assert.Equal(true,await CreateIntent());
                    Assert.Equal(operation,await Exec(owner,"SELECT operation_id FROM platform.get_installation_credential_intent($1,$2,$3,$4,'issuer','subject')",tenant,installation,work,activationToken));
                    Assert.Null(await Exec(owner,"SELECT operation_id FROM platform.get_installation_credential_intent($1,$2,$3,$4,'issuer','subject')",tenant,installation,work,activationToken+1));
                    Assert.Null(await Exec(owner,"SELECT operation_id FROM platform.get_installation_credential_intent($1,$2,$3,$4,'issuer','subject')",other,installation,work,activationToken));
                    var deniedRead=await Assert.ThrowsAsync<PostgresException>(() => Exec(app,"SELECT operation_id FROM platform.get_installation_credential_intent($1,$2,$3,$4,'issuer','subject')",tenant,installation,work,activationToken));
                    Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,deniedRead.SqlState);
                    if (scenario is "provision" or "combined-preparation" or "multi-origin-preparation" or "worker-preparation" or "bound-module-preparation" or "bound-module-no-actions" or "write-missing" or "write-recover" or "write-revoked" or "retire" or "retire-unavailable" or "retire-commit-unknown" or "retire-audit-failure" or "activation-permit" or "activation-permit-policy-changed" or "activation-permit-trust-revoked" or "activation-permit-delivery-missing" or "activation-permit-expired" or "activation-connector" or "activation-connector-commit-unknown" or "activation-connector-real-unknown" or "activation-http" or "activation-http-redirect" or "activation-http-invalid" or "activation-http-duplicate-type" or "activation-http-oversized" or "activation-http-untrusted" or "activation-http-health-invalid" or "activation-delivery" or "activation-delivery-audit-failure" or "activation-delivery-commit-unknown" or "activation-delivery-revoked" or "activation-preflight" or "activation-preflight-policy" or "activation-preflight-revoked" or "activation-preflight-retired" or "activation-preflight-health-expired" or "activation-preflight-health-invalid")
                    {
                        await using var vault=new VaultFixture(); await vault.StartAsync();
                        using var provider=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
                        if (scenario is "write-missing" or "write-recover" or "write-revoked") Assert.True(await InstallationCredentialIntentStore.BeginWriteAsync(owner,tenant,installation,work,activationToken,"issuer","subject",prepared,default,providerPin:await provider.ReadProviderPinAsync(default)));
                        var binding=new VaultSecretBinding(operation,generation,"challenge",fingerprint);
                        if (scenario is "combined-preparation" or "multi-origin-preparation" or "worker-preparation" or "bound-module-preparation" or "bound-module-no-actions")
                        {
                            await Exec(owner,"UPDATE platform.installation_work SET lease_until=clock_timestamp()+interval '5 minutes' WHERE tenant_id=$1 AND id=$2",tenant,work);
                            if (scenario is "bound-module-preparation" or "bound-module-no-actions")
                            {
                                await CheckBoundModulePreparationAsync(installation, activationToken, provider, vault, scenario=="bound-module-no-actions",cancelDuring,
                                    new(server,new Uri(origin),address,certificate,root.FullName,Convert.ToHexStringLower(SHA256.HashData(body)),signedHealthPath));
                                return;
                            }
                            var issuerRole="issuer_"+Guid.NewGuid().ToString("N"); var issuerPassword=Guid.NewGuid().ToString("N");
                            await Exec(admin,$"CREATE ROLE {PostgresFixture.Quote(issuerRole)} LOGIN PASSWORD '{issuerPassword}' NOSUPERUSER NOBYPASSRLS");
                            await Exec(admin,$"GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(issuerRole)}");
                            await DatabaseRoleGrants.ApplyInstallationIssuerRuntimeAsync(owner,issuerRole,db.ApplicationRole,default);
                            await using var restricted=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=issuerRole,Password=issuerPassword,Pooling=false }.ConnectionString);
                            await restricted.OpenAsync(); await DatabaseRoleGrants.ValidateInstallationIssuerRuntimeSelfAsync(restricted,issuerRole,db.ApplicationRole,default);
                            await using var actualIssuer=new KeycloakGateFixture(); await actualIssuer.StartAsync(origin,default);
                            using var issuerClient=KeycloakClientProvision.CreateLoopbackFixture(actualIssuer.Endpoint);
                            if (scenario=="worker-preparation")
                            {
                                foreach (var (requestedTenant, requestedInstallation) in new[] { (other, installation), (tenant, Guid.NewGuid()) })
                                {
                                    var rejected = await InstallationActivationPreparation.RunAuthorizedAsync(restricted, issuerRole,
                                        db.ApplicationRole, requestedTenant, requestedInstallation, work, activationToken, "issuer", "subject",
                                        "https://issuer.example", "fixture", KeycloakGateFixture.GateClientId, Guid.NewGuid(),
                                        provider, issuerClient, actualIssuer.AdminToken, default);
                                    Assert.Equal(IssuerProvisionResult.GuardRejected, rejected.Result);
                                }
                                await CheckAuthorityLeaseBindingAsync(installation);
                                await Exec(owner,"UPDATE platform.installation_work SET state='pending',lease_until=NULL,next_attempt_at=clock_timestamp(),issuer_attempt=12 WHERE tenant_id=$1 AND id=$2",tenant,work);
                                await using var source=NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=issuerRole,Password=issuerPassword,Pooling=false }.ConnectionString);
                                var page=await InstallationIssuerScan.ReadPageAsync(restricted,issuerRole,db.ApplicationRole,null,100,default);
                                Assert.Contains(tenant,page.Tenants);
                                var entered=new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                                var slowBuilder=WebApplication.CreateBuilder(); slowBuilder.Logging.ClearProviders();
                                slowBuilder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback,0));
                                await using (var slow=slowBuilder.Build())
                                {
                                    slow.Run(async context =>
                                    {
                                        if (context.Request.Method != "POST" || context.Request.Path != "/admin/realms/fixture/clients")
                                        {
                                            context.Response.StatusCode = 404;
                                            return;
                                        }
                                        using var buffer = new MemoryStream();
                                        await context.Request.Body.CopyToAsync(buffer);
                                        entered.TrySetResult(buffer.ToArray());
                                        CryptographicOperations.ZeroMemory(buffer.GetBuffer());
                                        try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); }
                                        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
                                    });
                                    await slow.StartAsync();
                                    using var slowIssuer=KeycloakClientProvision.CreateLoopbackFixture(new Uri(slow.Urls.Single()+"/"));
                                    var running=InstallationIssuerWorker.ProcessTenantAsync(source,issuerRole,db.ApplicationRole,tenant,"https://issuer.example","fixture",
                                        KeycloakGateFixture.GateClientId,provider,slowIssuer,actualIssuer.AdminToken,() => true,default,TimeSpan.FromMilliseconds(200));
                                    var captured = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                                    await Exec(owner,"UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",tenant,work);
                                    Assert.Equal("inactive", await Exec(owner, "UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject' RETURNING status", tenant));
                                    var lost=await Assert.ThrowsAsync<BootstrapProcessingException>(() => running);
                                    Assert.Equal("INSTALL_LEASE_LOST",lost.Reason);
                                    // Deliver the exact POST only after PostgreSQL invalidates the lease
                                    // and actor membership, and the originating worker has observed cancellation.
                                    try
                                    {
                                        using var delayed = new HttpClient { BaseAddress = actualIssuer.Endpoint };
                                        delayed.DefaultRequestHeaders.Authorization = new("Bearer", actualIssuer.AdminToken);
                                        using var delayedBody = new ByteArrayContent(captured);
                                        delayedBody.Headers.ContentType = new("application/json");
                                        using var created = await delayed.PostAsync("admin/realms/fixture/clients", delayedBody);
                                        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                                        using var payload = JsonDocument.Parse(captured);
                                        var clientId = payload.RootElement.GetProperty("clientId").GetString()!;
                                        var secret = payload.RootElement.GetProperty("secret").GetString()!;
                                        Assert.Equal(HttpStatusCode.Unauthorized, await actualIssuer.TryClientTokenAsync(clientId, secret, default));
                                    }
                                    finally { CryptographicOperations.ZeroMemory(captured); }
                                    Assert.Equal(true,await Exec(owner,"SELECT issuer_prepared_revision IS NULL FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
                                }
                                // Reauthorize the fixture actor for the existing fresh-lease recovery case.
                                Assert.Equal("active", await Exec(owner, "UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject' RETURNING status", tenant));
                                var freshnessChecks=0;
                                var stale=await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationIssuerWorker.ProcessTenantAsync(source,issuerRole,db.ApplicationRole,tenant,"https://issuer.example","fixture",
                                    KeycloakGateFixture.GateClientId,provider,issuerClient,actualIssuer.AdminToken,() => ++freshnessChecks==1,default));
                                Assert.Equal("INSTALL_ISSUER_CONFIGURATION_INVALID",stale.Reason);
                                Assert.Equal(true,await Exec(owner,"SELECT issuer_prepared_revision IS NULL FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
                                Assert.Equal("pending",await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
                                await Exec(owner,"UPDATE platform.installation_work SET next_attempt_at=clock_timestamp() WHERE tenant_id=$1 AND id=$2",tenant,work);
                                var processed=await InstallationIssuerWorker.ProcessTenantAsync(source,issuerRole,db.ApplicationRole,tenant,"https://issuer.example","fixture",
                                    KeycloakGateFixture.GateClientId,provider,issuerClient,actualIssuer.AdminToken,() => true,default);
                                Assert.True(processed);
                                Assert.Equal("pending",await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
                                Assert.Equal(await Exec(owner,"SELECT active_approval_revision FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation),
                                    await Exec(owner,"SELECT issuer_prepared_revision FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
                                Assert.Equal("client_disabled",await Exec(owner,"SELECT state FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
                                Assert.False(await InstallationIssuerWorker.ProcessTenantAsync(source,issuerRole,db.ApplicationRole,tenant,"https://issuer.example","fixture",
                                    KeycloakGateFixture.GateClientId,provider,issuerClient,actualIssuer.AdminToken,() => true,default));
                                return;
                            }
                            var preparation=await InstallationActivationPreparation.RunAuthorizedAsync(restricted,issuerRole,db.ApplicationRole,tenant,installation,work,activationToken,"issuer","subject",
                                "https://issuer.example","fixture",KeycloakGateFixture.GateClientId,Guid.NewGuid(),provider,issuerClient,actualIssuer.AdminToken,default);
                            Assert.Equal(IssuerProvisionResult.Disabled,preparation.Result);
                            Assert.Equal("stored",await Exec(owner,"SELECT state FROM platform.installation_credential_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                            Assert.Equal(scenario is "multi-origin-preparation" or "bound-module-preparation" ? 2L : 1L,await Exec(owner,"SELECT count(*) FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND installation_id=$2 AND state='client_disabled'",tenant,installation));
                            Assert.Equal("activating",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
                            var retry=await InstallationActivationPreparation.RunAuthorizedAsync(restricted,issuerRole,db.ApplicationRole,tenant,installation,work,activationToken,"issuer","subject",
                                "https://issuer.example","fixture",KeycloakGateFixture.GateClientId,Guid.NewGuid(),provider,issuerClient,actualIssuer.AdminToken,default);
                            Assert.Equal(IssuerProvisionResult.Disabled,retry.Result);
                            Assert.Equal(scenario=="multi-origin-preparation" ? 2L : 1L,await Exec(owner,"SELECT count(*) FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
                            if (scenario=="multi-origin-preparation")
                            {
                                var receiver=Guid.NewGuid(); const string issuerUrl="https://issuer.example/realms/fixture";
                                var client1=KeycloakClientProvision.ClientIdFor(installation,generation,origin);
                                var client2=KeycloakClientProvision.ClientIdFor(installation,generation,secondOrigin);
                                var snapshot=JsonSerializer.SerializeToUtf8Bytes(new {
                                    receivers=new[] { new { id=receiver,certificateSha256=new string('a',64),status="active" } },
                                    bindings=new[] {
                                        new { issuer=issuerUrl,clientId=client1,audience=origin,receiverId=receiver,tenantId=tenant,installationId=installation,generationId=generation,scopes=new[] { "demo.actions.invoke" },status="active" },
                                        new { issuer=issuerUrl,clientId=client2,audience=secondOrigin,receiverId=receiver,tenantId=tenant,installationId=installation,generationId=generation,scopes=new[] { "demo.actions.invoke" },status="active" }
                                    }
                                });
                                Assert.Equal(1L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,snapshot,0,Guid.NewGuid(),default));
                                var uuid1=(Guid)(await Exec(owner,"SELECT operation_id FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND installation_id=$2 AND audience=$3",tenant,installation,origin))!;
                                var uuid2=(Guid)(await Exec(owner,"SELECT operation_id FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND installation_id=$2 AND audience=$3",tenant,installation,secondOrigin))!;
                                Assert.True(await InstallationIssuerBinding.RegisterAsync(owner,tenant,installation,generation,issuerUrl,client1,origin,"https://issuer.example","fixture",uuid1,Guid.NewGuid(),default));
                                Assert.Equal(false,await Exec(owner,"SELECT platform.register_installation_issuer_binding($1,$2,$3,$4,1,$5,$6,$7,'https://issuer.example','fixture',$8,$9)",tenant,installation,generation,receiver,issuerUrl,client2,secondOrigin,Guid.NewGuid(),Guid.NewGuid()));
                                Assert.Equal(false,await Exec(owner,"SELECT platform.register_installation_issuer_binding($1,$2,$3,$4,1,$5,$6,$7,'https://issuer.example','fixture',$8,$9)",tenant,installation,generation,receiver,issuerUrl,client2+"-wrong",secondOrigin,uuid2,Guid.NewGuid()));
                                Assert.True(await InstallationIssuerBinding.RegisterAsync(owner,tenant,installation,generation,issuerUrl,client2,secondOrigin,"https://issuer.example","fixture",uuid2,Guid.NewGuid(),default));
                                await using var migrationContext=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
                                    p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
                                await Assert.ThrowsAsync<PostgresException>(() => migrationContext.GetService<IMigrator>().MigrateAsync("20261128820000_InstallationIssuerPreparationQueue"));
                                Assert.Equal(2L,await Exec(owner,"SELECT count(*) FROM platform.installation_issuer_bindings WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
                            }
                            await Exec(owner,"UPDATE platform.installation_work SET state='pending',lease_until=NULL,next_attempt_at=clock_timestamp() WHERE tenant_id=$1 AND id=$2",tenant,work);
                            Assert.Null(await InstallationIssuerQueue.ClaimAsync(restricted,other,default));
                            await using var contender=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=issuerRole,Password=issuerPassword,Pooling=false }.ConnectionString);
                            await contender.OpenAsync();
                            var competing=await Task.WhenAll(InstallationIssuerQueue.ClaimAsync(restricted,tenant,default),InstallationIssuerQueue.ClaimAsync(contender,tenant,default));
                            var queued=Assert.Single(competing.Where(item => item is not null));
                            Assert.NotNull(queued); Assert.Equal(installation,queued.InstallationId); Assert.Equal(work,queued.WorkId);
                            Assert.Null(await InstallationIssuerQueue.ClaimAsync(restricted,tenant,default));
                            Assert.False(await InstallationIssuerQueue.ReleaseAsync(restricted,other,queued,default));
                            Assert.False(await InstallationIssuerQueue.ReleaseAsync(restricted,tenant,queued with { ClaimToken=queued.ClaimToken+1 },default));
                            Assert.False(await InstallationIssuerQueue.CompleteAsync(restricted,tenant,queued with { ClaimToken=queued.ClaimToken+1 },default));
                            await Exec(owner,"UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2",tenant,work);
                            Assert.False(await InstallationIssuerQueue.ReleaseAsync(restricted,tenant,queued,default));
                            Assert.False(await InstallationIssuerQueue.CompleteAsync(restricted,tenant,queued,default));
                            var reclaimed=await InstallationIssuerQueue.ClaimAsync(contender,tenant,default);
                            Assert.NotNull(reclaimed); Assert.True(reclaimed.ClaimToken>queued.ClaimToken);
                            queued=reclaimed;
                            Assert.True(await InstallationIssuerQueue.CompleteAsync(restricted,tenant,queued,default));
                            Assert.False(await InstallationIssuerQueue.ReleaseAsync(restricted,tenant,queued,default));
                            Assert.Null(await InstallationIssuerQueue.ClaimAsync(restricted,tenant,default));
                            Assert.Equal("pending",await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
                            if (scenario=="multi-origin-preparation")
                            {
                                var issuerOperations=new[] {
                                    (Guid)(await Exec(owner,"SELECT operation_id FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND installation_id=$2 AND audience=$3",tenant,installation,origin))!,
                                    (Guid)(await Exec(owner,"SELECT operation_id FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND installation_id=$2 AND audience=$3",tenant,installation,secondOrigin))!
                                };
                                await Exec(owner,"UPDATE platform.installations SET phase='active',revision=6,active_generation_id=$3,last_health_at=clock_timestamp() WHERE tenant_id=$1 AND id=$2",tenant,installation,generation);
                                Assert.Equal("pending",await Exec(owner,"SELECT platform.begin_installation_disable($1,$2,'issuer','subject',6,$3)",tenant,installation,Guid.NewGuid()));
                                using var retirement=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateRetirementWorkerAsync(),allowInsecureLoopback:true);
                                using var disableClient=KeycloakClientDisable.CreateLoopbackFixture(actualIssuer.Endpoint);
                                var disabled=new List<Guid>();
                                Task<bool> Disable(InstallationDisableIssuer target,CancellationToken ct) { disabled.Add(target.ClientUuid); return disableClient.DisableAsync(actualIssuer.AdminToken,target.Realm,target.ClientUuid,target.ClientId,target.CorrelationId,ct); }
                                var finished=false;
                                for (var attempt=0; attempt<4 && !finished; attempt++)
                                {
                                    try { finished=await InstallationDisableWorker.RunAsync(owner,tenant,installation,6,Disable,retirement,default); }
                                    catch (VaultSecretException error) when (error.Reason=="VAULT_RETIRE_UNKNOWN") { }
                                    if (!finished) { await Task.Delay(1200); await Exec(owner,"UPDATE platform.installation_disable_intents SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND installation_id=$2 AND state='revoking'",tenant,installation); }
                                }
                                Assert.True(finished);
                                Assert.All(issuerOperations,id => Assert.Contains(id,disabled));
                                Assert.Equal(2L,await Exec(owner,"SELECT count(*) FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND installation_id=$2 AND retirement_state='retired'",tenant,installation));
                            }
                            return;
                        }
                        byte[]? priorKey=null;
                        if (scenario is "write-recover" or "write-revoked")
                        {
                            priorKey=RandomNumberGenerator.GetBytes(32);
                            await provider.CreateAsync(binding,priorKey,default);
                        }
                        if (scenario=="write-revoked")
                            await Exec(owner,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                        var outcome=await InstallationCredentialProvisioner.ProvisionAsync(owner,tenant,installation,work,activationToken,"issuer","subject",Guid.NewGuid(),provider,default);
                        if (scenario=="write-revoked")
                        {
                            Assert.Equal(CredentialProvisionResult.GuardRejected,outcome.Result);
                            Assert.Equal("writing",await Exec(owner,"SELECT state FROM platform.installation_credential_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                            Assert.Equal("activating",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
                            CryptographicOperations.ZeroMemory(priorKey!);
                            return;
                        }
                        Assert.Equal(scenario!="write-missing" ? CredentialProvisionResult.Stored : CredentialProvisionResult.RemediationRequired,outcome.Result);
                        Assert.NotEqual(Guid.Empty,outcome.CorrelationId);
                        Assert.Equal(scenario!="write-missing" ? "stored" : "writing",await Exec(owner,"SELECT state FROM platform.installation_credential_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                        if (scenario!="write-missing")
                        {
                            using var recovered=await provider.ReadExactAsync(binding,1,default); Assert.Equal(32,recovered.Bytes.Length);
                            if (priorKey is not null) { Assert.True(CryptographicOperations.FixedTimeEquals(priorKey,recovered.Bytes.Span)); CryptographicOperations.ZeroMemory(priorKey); }
                            Assert.Equal(CredentialProvisionResult.Stored,(await InstallationCredentialProvisioner.ProvisionAsync(owner,tenant,installation,work,activationToken,"issuer","subject",Guid.NewGuid(),provider,default)).Result);
                            if (sshDelivery)
                            {
                                await Exec(owner,"UPDATE platform.installation_work SET lease_until=clock_timestamp()+interval '5 minutes' WHERE tenant_id=$1 AND id=$2",tenant,work);
                                var challenge=new Uri(origin+"/.well-known/crm-installation-challenge");
                                var pin=await provider.ReadProviderPinAsync(default);
                                var descriptor=string.Join("\n","crm-demo-binding-v1",tenant,installation,generation,operation,"1",fingerprint,pin,challenge.AbsoluteUri);
                                var digest=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(descriptor)));
                                var sshDirectory=Directory.CreateTempSubdirectory("crm-ssh-").FullName;
                                try
                                {
                                    var start=new System.Diagnostics.ProcessStartInfo("/usr/bin/python3") { RedirectStandardOutput=true,RedirectStandardError=true };
                                    foreach (var value in new[]{Path.Combine(root.FullName,"tests/Integration/delivery-sshd-fixture.py"),sshDirectory,digest,address.ToString()})
                                        start.ArgumentList.Add(value);
                                    using var sshd=System.Diagnostics.Process.Start(start)!;
                                    try
                                    {
                                        var port=int.Parse((await sshd.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!);
                                        using (var ready=new TcpClient())
                                        {
                                            for (var attempt=0;;attempt++)
                                            {
                                                try { await ready.ConnectAsync(address,port); break; }
                                                catch (SocketException) when (attempt<20) { await Task.Delay(50); }
                                            }
                                        }
                                        var recipient=new InstallationSshRecipient(challenge,address,port,Environment.UserName,
                                            Path.Combine(sshDirectory,"client"),Path.Combine(sshDirectory,"known"),ranges);
                                        async Task<bool> Deliver(Guid t, InstallationSshRecipient target) =>
                                            (await InstallationCredentialDelivery.DeliverAsync(owner,t,installation,work,activationToken,"issuer","subject",
                                                provider,target,Guid.NewGuid(),default)).Confirmed;
                                        if (receiverPreflight)
                                        {
                                            await Exec(owner,"SELECT platform.create_tenant_with_owner($1,'Tenant B','issuer','tenant-b-owner','correlation')",other);
                                            await using var appB=new NpgsqlConnection(db.ApplicationConnectionString);
                                            await appB.OpenAsync();
                                            await Exec(appB,"SELECT set_config('crm.tenant_id',$1,false)",other.ToString());
                                            const string visible="SELECT count(*) FROM platform.installations WHERE id=$1";
                                            Assert.Equal(1L,await Exec(app,visible,installation));
                                            Assert.Equal(0L,await Exec(appB,visible,installation));
                                            await using var runtimeWorker=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) {
                                                Username=workerRole,Password=workerPassword,Pooling=false
                                            }.ConnectionString);
                                            await runtimeWorker.OpenAsync();
                                            const string preflightAccess="SELECT has_function_privilege(current_user,'platform.get_installation_challenge(uuid,uuid,uuid,bigint,text,text,uuid)','EXECUTE')";
                                            const string confirm="SELECT platform.confirm_installation_credential_delivery($1,$2,$3,$4,'issuer','subject',$5,$6,1,'challenge',$7)";
                                            foreach (var restricted in new[] { app,appB,runtimeWorker })
                                            {
                                                Assert.Equal(false,await Exec(restricted,preflightAccess));
                                                var deliveryDenied=await Assert.ThrowsAsync<PostgresException>(()=>Exec(restricted,confirm,tenant,installation,work,activationToken,operation,generation,Guid.NewGuid()));
                                                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,deliveryDenied.SqlState);
                                            }
                                            Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_credential_deliveries WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                                            Assert.True(await Deliver(tenant,recipient));
                                            var delivered=Path.Combine(sshDirectory,"challenge.key");
                                            Assert.True(File.Exists(delivered));
                                            Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.installation_credential_deliveries WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                                            Assert.Equal(true,await Exec(owner,"SELECT to_regprocedure('platform.issue_delegated_installation_challenge(uuid,bytea,bytea,uuid,bytea)') IS NOT NULL"));
                                            // The module owns the signed HTTPS origin after manifest download.
                                            // No fixture handler can answer the production preflight requests.
                                            await server.StopAsync();
                                            var dll=Path.Combine(root.FullName,"examples/demo-module/bin/Release/net10.0/DemoModule.dll");
                                            var hash=Convert.ToHexStringLower(SHA256.HashData(body));
                                            var postCounts=Path.Combine(sshDirectory,"receiver-post-observations");
                                            await File.WriteAllTextAsync(postCounts,"");
                                            int Posts(Guid challenge) => File.ReadAllLines(postCounts).Count(line=>line==challenge.ToString("D"));
                                            await IndependentReceiverTests.WithHttpsReceiverAsync(dll,sshDirectory,new Uri(origin),certificate,
                                                installation,hash,delivered,recovered.Bytes,async receiver =>
                                            {
                                                // DBA setup only. A fresh operator session inherits these safe logging defaults.
                                                var migrationRole=PostgresFixture.Quote(db.MigrationRole);
                                                await Exec(admin,$"ALTER ROLE {migrationRole} SET log_parameter_max_length=0; ALTER ROLE {migrationRole} SET log_parameter_max_length_on_error=0");
                                                var connection=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString) { Pooling=false };
                                                await using var operatorSession=new NpgsqlConnection(connection.ConnectionString);
                                                await operatorSession.OpenAsync();
                                                Assert.Equal(true,await Exec(operatorSession,"SELECT NOT rolsuper AND NOT rolbypassrls FROM pg_roles WHERE rolname=current_user"));
                                                await using var connector=new InstallationActivationCapabilityClient(connection.ConnectionString,Dns.GetHostAddressesAsync);
                                                using var http=new InstallationActivationHttpClient(certificate);
                                                var challengeRole="challenge_"+Guid.NewGuid().ToString("N");
                                                await using var executor=await CreateAuthorityLoginAsync(challengeRole);
                                                await DatabaseRoleGrants.ApplyChallengeAuthorityAsync(owner,challengeRole,db.ApplicationRole,default);
                                                await Exec(admin,$"ALTER ROLE {PostgresFixture.Quote(challengeRole)} SET log_parameter_max_length=0; ALTER ROLE {PostgresFixture.Quote(challengeRole)} SET log_parameter_max_length_on_error=0");
                                                await executor.CloseAsync(); await executor.OpenAsync();
                                                await using var peerTls=await IssuerAuthorityTlsFixture.StartAsync();
                                                peerTls.PrimeCurrentCrl();
                                                var peer=peerTls.Client.GetCertHash(HashAlgorithmName.SHA256);
                                                Assert.Null(await ActivationChallengeDelegation.EnrollAsync(operatorSession,other,installation,work,activationToken,generation,challengeRole,db.ApplicationRole,peer,default));
                                                Assert.Null(await ActivationChallengeDelegation.EnrollAsync(operatorSession,tenant,installation,work,activationToken+1,generation,challengeRole,db.ApplicationRole,peer,default));
                                                using var authorization=await ActivationChallengeDelegation.EnrollAsync(operatorSession,tenant,installation,work,activationToken,
                                                    generation,challengeRole,db.ApplicationRole,peer,default);
                                                Assert.NotNull(authorization);
                                                Assert.Equal(false,await Exec(executor,"SELECT has_function_privilege(current_user,'platform.issue_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea)','EXECUTE')"));
                                                Assert.Equal(false,await Exec(executor,"SELECT has_table_privilege(current_user,'platform.activation_challenge_delegations','SELECT')"));
                                                Task<IssuedInstallationChallenge> Request(X509Certificate2 cert,NpgsqlConnection dbSession) =>
                                                    peerTls.ExchangeAsync(cert,peerTls.ServerFingerprint,(tls,ct)=>authorization.IssueAsync(dbSession,tls,[peerTls.Root],ct));
                                                var wrongPeer=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Request(peerTls.Other,executor));
                                                Assert.Equal("INSTALL_CHALLENGE_DELEGATION_DENIED",wrongPeer.Reason);
                                                Assert.NotEqual(Guid.Empty,wrongPeer.CorrelationId);
                                                const string countChallenges="SELECT count(*) FROM platform.installation_challenges WHERE tenant_id=$1 AND installation_id=$2";
                                                await Exec(owner,"UPDATE platform.memberships SET status='inactive',version=version+1 WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                                                var revoked=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Request(peerTls.Client,executor));
                                                Assert.Equal("INSTALL_CHALLENGE_DELEGATION_DENIED",revoked.Reason);
                                                Assert.Equal(0L,await Exec(owner,countChallenges,tenant,installation));
                                                await Exec(owner,"UPDATE platform.memberships SET status='active',version=version+1 WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                                                Assert.Equal("INSTALL_CHALLENGE_DELEGATION_DENIED",(await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Request(peerTls.Client,executor))).Reason);
                                                // Mint fresh consent after the fixture operator restores the actor.
                                                using var fresh=await ActivationChallengeDelegation.EnrollAsync(operatorSession,tenant,installation,work,activationToken,generation,challengeRole,db.ApplicationRole,peer,default,verifyResponse:true);
                                                Assert.NotNull(fresh);
                                                await using var competitor=await executor.CloneWithAsync(executor.ConnectionString);
                                                await competitor.OpenAsync();
                                                async Task<IssuedInstallationChallenge?> Race(NpgsqlConnection session)
                                                {
                                                    try { return await peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,(tls,ct)=>fresh.IssueAsync(session,tls,[peerTls.Root],ct)); }
                                                    catch (BootstrapProcessingException error) when (error.Reason=="INSTALL_CHALLENGE_DELEGATION_DENIED") { return null; }
                                                }
                                                var outcomes=await Task.WhenAll(Race(executor),Race(competitor));
                                                var delegated=Assert.Single(outcomes.Where(o=>o is not null))!;
                                                Assert.Equal(1L,await Exec(owner,countChallenges,tenant,installation));
                                                Assert.Null(await Race(executor));
                                                var sendDisabled=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,
                                                    (tls,ct)=>fresh.SendChallengeAsync(executor,tls,[peerTls.Root],http,delegated,ct)));
                                                Assert.Equal("INSTALL_CHALLENGE_DELEGATION_DENIED",sendDisabled.Reason);
                                                using (var capability=await connector.IssueAsync(tenant,installation,work,activationToken,"issuer","subject","challenge",Guid.NewGuid(),default))
                                                using (var answer=await http.ChallengeAsync(connector,capability,delegated,default))
                                                {
                                                    using var reader=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateChallengeReaderAsync(operation,generation),allowInsecureLoopback:true);
                                                    Task<bool> Verify(X509Certificate2 cert,IssuedInstallationChallenge presented,ReadOnlyMemory<byte> response) =>
                                                        peerTls.ExchangeAsync(cert,peerTls.ServerFingerprint,async (tls,ct)=>
                                                        {
                                                            await fresh.VerifyResponseAsync(executor,tls,[peerTls.Root],reader,presented,response,ct);
                                                            return true;
                                                        });
                                                    async Task Denied(X509Certificate2 cert,IssuedInstallationChallenge presented,ReadOnlyMemory<byte> response)
                                                    {
                                                        var refusal=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Verify(cert,presented,response));
                                                        Assert.Equal("INSTALL_CHALLENGE_RESPONSE_DENIED",refusal.Reason);
                                                        Assert.NotEqual(Guid.Empty,refusal.CorrelationId);
                                                    }
                                                    await Denied(peerTls.Other,delegated,answer.Bytes);
                                                    await Denied(peerTls.Client,delegated with { ChallengeId=Guid.NewGuid() },answer.Bytes);
                                                    await Denied(peerTls.Client,delegated with { InstallationId=Guid.NewGuid() },answer.Bytes);
                                                    var invalid=JsonNode.Parse(answer.Bytes.Span)!.AsObject();
                                                    invalid["signature"]=Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
                                                    await Denied(peerTls.Client,delegated,JsonSerializer.SerializeToUtf8Bytes(invalid));
                                                    var tooBroad=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,
                                                        (tls,ct)=>CheckWith(provider,executor,tls,ct)));
                                                    Assert.Equal("INSTALL_CHALLENGE_RESPONSE_DENIED",tooBroad.Reason);
                                                    async Task<bool> CheckWith(VaultKv2SecretStore selected,NpgsqlConnection session,System.Net.Security.SslStream tls,CancellationToken ct)
                                                    {
                                                        await fresh.VerifyResponseAsync(session,tls,[peerTls.Root],selected,delegated,answer.Bytes,ct);
                                                        return true;
                                                    }
                                                    Assert.True(await Verify(peerTls.Client,delegated,answer.Bytes));
                                                    var dial=new NpgsqlConnectionStringBuilder(executor.ConnectionString) { SslMode=SslMode.Disable,Pooling=false };
                                                    await using (var proxy=await PostgresCommitDropProxy.StartAsync(dial.Host!,dial.Port))
                                                    {
                                                        dial.Host="127.0.0.1"; dial.Port=proxy.Port;
                                                        await using var paused=await executor.CloneWithAsync(dial.ConnectionString); await paused.OpenAsync();
                                                        proxy.PauseNextCommit();
                                                        var pending=peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,(tls,ct)=>CheckWith(reader,paused,tls,ct));
                                                        try
                                                        {
                                                            await proxy.ResultPaused.WaitAsync(TimeSpan.FromSeconds(3));
                                                            Assert.Equal(false,await Exec(owner,"UPDATE platform.activation_challenge_delegations SET verify_response=false WHERE issued=$1 RETURNING verify_response",delegated.ChallengeId));
                                                            var reenable=await Assert.ThrowsAsync<PostgresException>(()=>Exec(owner,"UPDATE platform.activation_challenge_delegations SET verify_response=true WHERE issued=$1",delegated.ChallengeId));
                                                            Assert.Equal(PostgresErrorCodes.CheckViolation,reenable.SqlState);
                                                            Assert.Equal("activation_response_regrant",reenable.ConstraintName);
                                                        }
                                                        finally { proxy.ReleaseResult(); }
                                                        var fenced=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>pending);
                                                        Assert.Equal("INSTALL_CHALLENGE_RESPONSE_DENIED",fenced.Reason);
                                                    }
                                                    await Denied(peerTls.Client,delegated,answer.Bytes);
                                                    Assert.Equal(false,await Exec(executor,"SELECT has_function_privilege(current_user,'platform.consume_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea)','EXECUTE')"));
                                                    Assert.Equal(true,await Exec(owner,"SELECT consumed_at IS NULL FROM platform.installation_challenges WHERE tenant_id=$1 AND id=$2",tenant,delegated.ChallengeId));
                                                    await using (var tx=await operatorSession.BeginTransactionAsync())
                                                    {
                                                        Assert.True(await InstallationChallengeConsumer.VerifyAndConsumeAsync(operatorSession,tx,tenant,installation,work,activationToken,
                                                            "issuer","subject",generation,delegated,answer.Bytes,recovered.Bytes,default));
                                                        await tx.CommitAsync();
                                                    }
                                                    await Denied(peerTls.Client,delegated,answer.Bytes);
                                                }
                                                async Task<ActivationChallengeDelegation> Enroll() => Assert.IsType<ActivationChallengeDelegation>(
                                                    await ActivationChallengeDelegation.EnrollAsync(operatorSession,tenant,installation,work,activationToken,generation,challengeRole,db.ApplicationRole,peer,default));
                                                async Task<Guid> GrantId(ActivationChallengeDelegation grant) =>
                                                    (await Assert.ThrowsAsync<BootstrapProcessingException>(()=>peerTls.ExchangeAsync(peerTls.Other,peerTls.ServerFingerprint,
                                                        (tls,ct)=>grant.IssueAsync(executor,tls,[peerTls.Root],ct)))).CorrelationId;
                                                using var lostAck=await Enroll();
                                                var lostId=await GrantId(lostAck);
                                                var options=new NpgsqlConnectionStringBuilder(executor.ConnectionString) { SslMode=SslMode.Disable,Pooling=false };
                                                await using (var proxy=await PostgresCommitDropProxy.StartAsync(options.Host!,options.Port))
                                                {
                                                    options.Host="127.0.0.1"; options.Port=proxy.Port;
                                                    await using var interrupted=await executor.CloneWithAsync(options.ConnectionString);
                                                    await interrupted.OpenAsync();
                                                    proxy.DropNextCommitAcknowledgement();
                                                    var uncertain=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,
                                                        (tls,ct)=>lostAck.IssueAsync(interrupted,tls,[peerTls.Root],ct)));
                                                    Assert.True(proxy.DroppedCommit);
                                                    Assert.Equal("INSTALL_COMMIT_UNKNOWN",uncertain.Reason);
                                                    Assert.Equal(lostId,uncertain.CorrelationId);
                                                }
                                                Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.activation_challenge_delegations g JOIN platform.installation_challenges c ON (g.tenant_id,g.installation_id,g.issued)=(c.tenant_id,c.installation_id,c.id) WHERE g.id=$1",lostId));
                                                var retried=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,
                                                    (tls,ct)=>lostAck.IssueAsync(executor,tls,[peerTls.Root],ct)));
                                                Assert.Equal("INSTALL_CHALLENGE_DELEGATION_DENIED",retried.Reason);
                                                Assert.Equal(lostId,retried.CorrelationId);
                                                Assert.Equal(2L,await Exec(owner,countChallenges,tenant,installation));

                                                using var expiring=await Enroll();
                                                var expiresId=await GrantId(expiring);
                                                options=new NpgsqlConnectionStringBuilder(executor.ConnectionString) { SslMode=SslMode.Disable,Pooling=false };
                                                await using (var proxy=await PostgresCommitDropProxy.StartAsync(options.Host!,options.Port))
                                                {
                                                    options.Host="127.0.0.1"; options.Port=proxy.Port;
                                                    await using var delayed=await executor.CloneWithAsync(options.ConnectionString);
                                                    await delayed.OpenAsync();
                                                    await Exec(owner,"UPDATE platform.activation_challenge_delegations SET expires_at=clock_timestamp()+interval '4 seconds' WHERE id=$1",expiresId);
                                                    proxy.PauseChallengeResult();
                                                    var pending=peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,(tls,ct)=>expiring.IssueAsync(delayed,tls,[peerTls.Root],ct));
                                                    try
                                                    {
                                                        await proxy.ResultPaused.WaitAsync(TimeSpan.FromSeconds(3));
                                                        await Exec(owner,"SELECT pg_sleep(greatest(0,extract(epoch FROM expires_at-clock_timestamp())+0.1)) FROM platform.activation_challenge_delegations WHERE id=$1",expiresId);
                                                    }
                                                    finally { proxy.ReleaseResult(); }
                                                    var expired=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>pending);
                                                    Assert.Equal("INSTALL_CHALLENGE_DELEGATION_DENIED",expired.Reason);
                                                    Assert.Equal(expiresId,expired.CorrelationId);
                                                }
                                                Assert.Equal(true,await Exec(owner,"SELECT issued IS NULL FROM platform.activation_challenge_delegations WHERE id=$1",expiresId));
                                                Assert.Equal(2L,await Exec(owner,countChallenges,tenant,installation));
                                                using var evidence=await InstallationActivationPreflight.RunAsync(operatorSession,tenant,installation,work,activationToken,
                                                    "issuer","subject",provider,connector,http,default);
                                                var preflightContext=new InstallationActivationContext(tenant,installation,work,activationToken,"issuer","subject",generation);
                                                await using (var tx=await operatorSession.BeginTransactionAsync())
                                                {
                                                    Assert.False(await evidence.VerifyAndConsumeAsync(operatorSession,tx,preflightContext with { Tenant=other },default));
                                                    Assert.True(await evidence.VerifyAndConsumeAsync(operatorSession,tx,preflightContext,default));
                                                    await tx.RollbackAsync();
                                                }
                                                await using (var tx=await operatorSession.BeginTransactionAsync())
                                                {
                                                    Assert.True(await evidence.VerifyAndConsumeAsync(operatorSession,tx,preflightContext,default));
                                                    await tx.CommitAsync();
                                                }
                                                await using (var tx=await operatorSession.BeginTransactionAsync())
                                                    Assert.False(await evidence.VerifyAndConsumeAsync(operatorSession,tx,preflightContext,default));
                                                Assert.Equal("activating",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
                                                using var sendLost=await ActivationChallengeDelegation.EnrollAsync(operatorSession,tenant,installation,work,activationToken,
                                                    generation,challengeRole,db.ApplicationRole,peer,default,verifyResponse:true,sendChallenge:true);
                                                Assert.NotNull(sendLost);
                                                var lostChallenge=await peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,(tls,ct)=>sendLost.IssueAsync(executor,tls,[peerTls.Root],ct));
                                                var lostConnection=new NpgsqlConnectionStringBuilder(executor.ConnectionString) { SslMode=SslMode.Disable,Pooling=false };
                                                await using (var proxy=await PostgresCommitDropProxy.StartAsync(lostConnection.Host!,lostConnection.Port))
                                                {
                                                    lostConnection.Host="127.0.0.1"; lostConnection.Port=proxy.Port;
                                                    await using var interrupted=await executor.CloneWithAsync(lostConnection.ConnectionString);
                                                    await interrupted.OpenAsync();
                                                    proxy.DropNextCommitAcknowledgement();
                                                    var uncertain=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,
                                                        (tls,ct)=>sendLost.SendChallengeAsync(interrupted,tls,[peerTls.Root],http,lostChallenge,ct)));
                                                    Assert.True(proxy.DroppedCommit);
                                                    Assert.Equal("INSTALL_COMMIT_UNKNOWN",uncertain.Reason);
                                                    Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.activation_challenge_delegations g JOIN platform.installation_activation_permits p ON p.id=g.challenge_egress_permit AND p.tenant_id=g.tenant_id WHERE g.id=$1 AND p.consumed_at IS NOT NULL",uncertain.CorrelationId));
                                                }
                                                Assert.Equal(0,Posts(lostChallenge.ChallengeId));
                                                var spent=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,
                                                    (tls,ct)=>sendLost.SendChallengeAsync(executor,tls,[peerTls.Root],http,lostChallenge,ct)));
                                                Assert.Equal("INSTALL_CHALLENGE_DELEGATION_DENIED",spent.Reason);
                                                Assert.Equal(0,Posts(lostChallenge.ChallengeId));
                                                using var revokedBefore=await ActivationChallengeDelegation.EnrollAsync(operatorSession,tenant,installation,work,activationToken,
                                                    generation,challengeRole,db.ApplicationRole,peer,default,verifyResponse:true,sendChallenge:true);
                                                Assert.NotNull(revokedBefore);
                                                var refusedChallenge=await peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,(tls,ct)=>revokedBefore.IssueAsync(executor,tls,[peerTls.Root],ct));
                                                await Exec(owner,"UPDATE platform.activation_challenge_delegations SET send_challenge=false WHERE issued=$1",refusedChallenge.ChallengeId);
                                                var refused=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,
                                                    (tls,ct)=>revokedBefore.SendChallengeAsync(executor,tls,[peerTls.Root],http,refusedChallenge,ct)));
                                                Assert.Equal("INSTALL_CHALLENGE_DELEGATION_DENIED",refused.Reason);
                                                Assert.Equal(true,await Exec(owner,"SELECT challenge_egress_permit IS NULL FROM platform.activation_challenge_delegations WHERE issued=$1",refusedChallenge.ChallengeId));
                                                Assert.Equal(0,Posts(refusedChallenge.ChallengeId));
                                                // A fresh operator enrollment is required after permanent response revocation.
                                                using var replacement=await ActivationChallengeDelegation.EnrollAsync(operatorSession,tenant,installation,work,activationToken,
                                                    generation,challengeRole,db.ApplicationRole,peer,default,verifyResponse:true,sendChallenge:true,checkHealth:true);
                                                Assert.NotNull(replacement);
                                                var newChallenge=await peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,(tls,ct)=>replacement.IssueAsync(executor,tls,[peerTls.Root],ct));
                                                Task<bool> Health(ActivationChallengeDelegation grant,X509Certificate2 caller,IssuedInstallationChallenge presented,NpgsqlConnection? session=null) =>
                                                    peerTls.ExchangeAsync(caller,peerTls.ServerFingerprint,async (tls,ct)=>
                                                    {
                                                        await grant.CheckHealthAsync(session ?? executor,tls,[peerTls.Root],http,presented,ct);
                                                        return true;
                                                    });
                                                int HealthRequests() => File.ReadAllLines(postCounts).Count(line=>line=="GET "+signedHealthPath);
                                                var beforeHealth=HealthRequests();
                                                var readinessGets=File.ReadAllLines(postCounts).Count(line=>line=="GET /health");
                                                Assert.True(readinessGets>0);
                                                var earlyHealth=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Health(replacement,peerTls.Client,newChallenge));
                                                Assert.Equal("INSTALL_HEALTH_DENIED",earlyHealth.Reason);
                                                var missingHealthScope=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Health(sendLost,peerTls.Client,lostChallenge));
                                                Assert.Equal("INSTALL_HEALTH_DENIED",missingHealthScope.Reason);
                                                Task<InstallationActivationResponse> Send(IssuedInstallationChallenge value) =>
                                                    peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,(tls,ct)=>replacement.SendChallengeAsync(executor,tls,[peerTls.Root],http,value,ct));
                                                var otherPeer=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>peerTls.ExchangeAsync(peerTls.Other,peerTls.ServerFingerprint,
                                                    (tls,ct)=>replacement.SendChallengeAsync(executor,tls,[peerTls.Root],http,newChallenge,ct)));
                                                Assert.Equal("INSTALL_CHALLENGE_DELEGATION_DENIED",otherPeer.Reason);
                                                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Send(newChallenge with {ModuleId="wrong"}));
                                                async Task<InstallationActivationResponse> SendAfterRevocation()
                                                {
                                                    var options=new NpgsqlConnectionStringBuilder(executor.ConnectionString) {SslMode=SslMode.Disable,Pooling=false};
                                                    await using var proxy=await PostgresCommitDropProxy.StartAsync(options.Host!,options.Port);
                                                    options.Host="127.0.0.1"; options.Port=proxy.Port;
                                                    await using var paused=await executor.CloneWithAsync(options.ConnectionString);
                                                    await paused.OpenAsync();
                                                    proxy.PauseNextCommit();
                                                    var sending=peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,
                                                        (tls,ct)=>replacement.SendChallengeAsync(paused,tls,[peerTls.Root],http,newChallenge,ct));
                                                    try
                                                    {
                                                        await proxy.ResultPaused.WaitAsync(TimeSpan.FromSeconds(3));
                                                        Assert.Equal(0,Posts(newChallenge.ChallengeId));
                                                        Assert.Equal(true,await Exec(owner,"UPDATE platform.activation_challenge_delegations SET send_challenge=false WHERE issued=$1 RETURNING challenge_egress_permit IS NOT NULL",newChallenge.ChallengeId));
                                                    }
                                                    finally { proxy.ReleaseResult(); }
                                                    return await sending;
                                                }
                                                using var newAnswer=await SendAfterRevocation();
                                                Assert.Equal(1,Posts(newChallenge.ChallengeId));
                                                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Send(newChallenge));
                                                Assert.Equal(1,Posts(newChallenge.ChallengeId));
                                                Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.activation_challenge_delegations g JOIN platform.installation_activation_permits p ON p.id=g.challenge_egress_permit AND p.tenant_id=g.tenant_id WHERE g.issued=$1 AND p.consumed_at IS NOT NULL",newChallenge.ChallengeId));
                                                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Health(replacement,peerTls.Other,newChallenge));
                                                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Health(replacement,peerTls.Client,lostChallenge));
                                                var retarget=await Assert.ThrowsAsync<PostgresException>(()=>Exec(owner,
                                                    "UPDATE platform.activation_challenge_delegations SET health_target_hash=sha256('different path'::bytea) WHERE issued=$1",newChallenge.ChallengeId));
                                                Assert.Equal("delegated_health_regrant",retarget.ConstraintName);
                                                Assert.Equal(beforeHealth,HealthRequests());
                                                const string revokeHealth="UPDATE platform.activation_challenge_delegations SET health_origin=NULL,health_target_hash=NULL WHERE issued=$1 RETURNING health_egress_permit IS NOT NULL";
                                                var healthOptions=new NpgsqlConnectionStringBuilder(executor.ConnectionString) {SslMode=SslMode.Disable,Pooling=false};
                                                await using (var proxy=await PostgresCommitDropProxy.StartAsync(healthOptions.Host!,healthOptions.Port))
                                                {
                                                    healthOptions.Host="127.0.0.1"; healthOptions.Port=proxy.Port;
                                                    await using var paused=await executor.CloneWithAsync(healthOptions.ConnectionString);
                                                    await paused.OpenAsync();
                                                    proxy.PauseNextCommit();
                                                    var checking=Health(replacement,peerTls.Client,newChallenge,paused);
                                                    try
                                                    {
                                                        await proxy.ResultPaused.WaitAsync(TimeSpan.FromSeconds(3));
                                                        Assert.Equal(true,await Exec(owner,revokeHealth,newChallenge.ChallengeId));
                                                        Assert.Equal(beforeHealth,HealthRequests());
                                                    }
                                                    finally { proxy.ReleaseResult(); }
                                                    Assert.True(await checking);
                                                }
                                                await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Health(replacement,peerTls.Client,newChallenge));
                                                Assert.Equal(beforeHealth+1,HealthRequests());
                                                Assert.Equal(readinessGets,File.ReadAllLines(postCounts).Count(line=>line=="GET /health"));
                                                Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.activation_challenge_delegations g JOIN platform.installation_activation_permits p ON p.id=g.health_egress_permit AND p.tenant_id=g.tenant_id WHERE g.issued=$1 AND p.kind='health' AND p.consumed_at IS NOT NULL",newChallenge.ChallengeId));
                                                async Task CheckHealthFailure(HealthInterruption interruption)
                                                {
                                                    using var grant=await ActivationChallengeDelegation.EnrollAsync(operatorSession,tenant,installation,work,activationToken,
                                                        generation,challengeRole,db.ApplicationRole,peer,default,verifyResponse:true,sendChallenge:true,checkHealth:true);
                                                    Assert.NotNull(grant);
                                                    var challenge=await peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,(tls,ct)=>grant.IssueAsync(executor,tls,[peerTls.Root],ct));
                                                    using var answer=await peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,
                                                        (tls,ct)=>grant.SendChallengeAsync(executor,tls,[peerTls.Root],http,challenge,ct));
                                                    var initial=HealthRequests();
                                                    if (interruption!=HealthInterruption.RevokeBeforeSpend)
                                                    {
                                                        var options=new NpgsqlConnectionStringBuilder(executor.ConnectionString) {SslMode=SslMode.Disable,Pooling=false};
                                                        await using var proxy=await PostgresCommitDropProxy.StartAsync(options.Host!,options.Port);
                                                        options.Host="127.0.0.1"; options.Port=proxy.Port;
                                                        await using var interrupted=await executor.CloneWithAsync(options.ConnectionString);
                                                        await interrupted.OpenAsync();
                                                        if (interruption==HealthInterruption.LoseAcknowledgement)
                                                        {
                                                            proxy.DropNextCommitAcknowledgement();
                                                            var unknown=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Health(grant,peerTls.Client,challenge,interrupted));
                                                            Assert.True(proxy.DroppedCommit);
                                                            Assert.Equal("INSTALL_COMMIT_UNKNOWN",unknown.Reason);
                                                            Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.activation_challenge_delegations g JOIN platform.installation_activation_permits p ON (p.id,p.tenant_id)=(g.health_egress_permit,g.tenant_id) WHERE g.id=$1 AND g.issued=$2 AND p.kind='health' AND p.consumed_at IS NOT NULL",unknown.CorrelationId,challenge.ChallengeId));
                                                        }
                                                        else
                                                        {
                                                            proxy.PauseNextCommit();
                                                            var checking=Health(grant,peerTls.Client,challenge,interrupted);
                                                            try
                                                            {
                                                                await proxy.ResultPaused.WaitAsync(TimeSpan.FromSeconds(3));
                                                                Assert.Equal(true,await Exec(owner,revokeHealth,challenge.ChallengeId));
                                                                await Task.Delay(TimeSpan.FromSeconds(5.1));
                                                            }
                                                            finally { proxy.ReleaseResult(); }
                                                            var expired=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>checking);
                                                            Assert.Equal("INSTALL_HEALTH_DENIED",expired.Reason);
                                                        }
                                                    }
                                                    else Assert.Equal(false,await Exec(owner,revokeHealth,challenge.ChallengeId));
                                                    Assert.Equal(initial,HealthRequests());
                                                    var denied=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Health(grant,peerTls.Client,challenge));
                                                    Assert.Equal("INSTALL_HEALTH_DENIED",denied.Reason);
                                                    Assert.Equal(interruption!=HealthInterruption.RevokeBeforeSpend,await Exec(owner,"SELECT health_egress_permit IS NOT NULL FROM platform.activation_challenge_delegations WHERE issued=$1",challenge.ChallengeId));
                                                    Assert.Equal(initial,HealthRequests());
                                                    Assert.Equal(readinessGets,File.ReadAllLines(postCounts).Count(line=>line=="GET /health"));
                                                }
                                                await CheckHealthFailure(HealthInterruption.RevokeBeforeSpend);
                                                await CheckHealthFailure(HealthInterruption.LoseAcknowledgement);
                                                await CheckHealthFailure(HealthInterruption.ExpireAfterSpend);
                                                using var scopedReader=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateChallengeReaderAsync(operation,generation),allowInsecureLoopback:true);
                                                Task<bool> Observe(NpgsqlConnection session) => peerTls.ExchangeAsync(peerTls.Client,peerTls.ServerFingerprint,async (tls,ct)=>
                                                {
                                                    await replacement.VerifyResponseAsync(session,tls,[peerTls.Root],scopedReader,newChallenge,newAnswer.Bytes,ct);
                                                    return true;
                                                });
                                                var betweenStores=new NpgsqlConnectionStringBuilder(executor.ConnectionString) { SslMode=SslMode.Disable,Pooling=false };
                                                await using (var proxy=await PostgresCommitDropProxy.StartAsync(betweenStores.Host!,betweenStores.Port))
                                                {
                                                    betweenStores.Host="127.0.0.1"; betweenStores.Port=proxy.Port;
                                                    await using var paused=await executor.CloneWithAsync(betweenStores.ConnectionString); await paused.OpenAsync();
                                                    // The second BEGIN follows the exact KV read and MAC check, before the final CRM observation.
                                                    proxy.PauseBeginAcknowledgement(2);
                                                    var verified=Observe(paused);
                                                    try
                                                    {
                                                        await proxy.ResultPaused.WaitAsync(TimeSpan.FromSeconds(3));
                                                        Assert.Equal(HttpStatusCode.NoContent,await vault.SoftDeleteAsync(operation,generation));
                                                    }
                                                    finally { proxy.ReleaseResult(); }
                                                    Assert.True(await verified);
                                                }
                                                var deleted=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Observe(executor));
                                                Assert.Equal("INSTALL_CHALLENGE_RESPONSE_UNAVAILABLE",deleted.Reason);
                                                Assert.Equal(true,await Exec(owner,"SELECT consumed_at IS NULL FROM platform.installation_challenges WHERE tenant_id=$1 AND id=$2",tenant,newChallenge.ChallengeId));
                                                using var action=await receiver.PostAsJsonAsync("api/v1/actions/echo",new { });
                                                Assert.Equal(HttpStatusCode.ServiceUnavailable,action.StatusCode);
                                            },postCounts,signedHealthPath);
                                            return;
                                        }
                                        var hold=Path.Combine(sshDirectory,"hold");
                                        var pending=Path.Combine(sshDirectory,"pending");
                                        async Task WaitForReceiptAsync()
                                        {
                                            for (var attempt=0;attempt<120 && !File.Exists(pending);attempt++) await Task.Delay(50);
                                            Assert.True(File.Exists(pending));
                                        }
                                        if (remountDuringReceipt)
                                        {
                                            await File.WriteAllTextAsync(hold,"");
                                            var waiting=Deliver(tenant,recipient);
                                            await WaitForReceiptAsync();
                                            using var vaultAdmin=new HttpClient { BaseAddress=vault.Endpoint };
                                            vaultAdmin.DefaultRequestHeaders.TryAddWithoutValidation("X-Vault-Token",vault.Token);
                                            using var removed=await vaultAdmin.DeleteAsync("v1/sys/mounts/fixture");
                                            removed.EnsureSuccessStatusCode();
                                            using var replaced=await vaultAdmin.PostAsJsonAsync("v1/sys/mounts/fixture",new {type="kv",options=new {version="2"}});
                                            replaced.EnsureSuccessStatusCode();
                                            Assert.NotEqual(pin,await provider.ReadProviderPinAsync(default));
                                            File.Delete(hold);
                                            Assert.False(await waiting);
                                            Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_credential_deliveries WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                                            return;
                                        }
                                        Assert.False(await Deliver(other,recipient));
                                        Assert.False(await Deliver(tenant,recipient with {Challenge=new Uri("https://other.example/")}));
                                        var known=await File.ReadAllTextAsync(recipient.KnownHostsFile);
                                        var otherPublic=(await File.ReadAllTextAsync(Path.Combine(sshDirectory,"client.pub"))).Split(' ')[1];
                                        await File.WriteAllTextAsync(recipient.KnownHostsFile,$"crm-{digest} ssh-ed25519 {otherPublic}\n");
                                        await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Deliver(tenant,recipient));
                                        var installed=Path.Combine(sshDirectory,"challenge.key");
                                        Assert.False(File.Exists(installed));
                                        await File.WriteAllTextAsync(recipient.KnownHostsFile,known);
                                        await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Deliver(tenant,recipient with { IdentityFile=Path.Combine(sshDirectory,"host") }));
                                        Assert.False(File.Exists(installed));
                                        await using (var secondVault=new VaultFixture())
                                        {
                                            await secondVault.StartAsync();
                                            using var differentSource=new VaultKv2SecretStore(secondVault.Endpoint,"fixture",secondVault.Token,allowInsecureLoopback:true);
                                            Assert.False((await InstallationCredentialDelivery.DeliverAsync(owner,tenant,installation,work,activationToken,"issuer","subject",
                                                differentSource,recipient,Guid.NewGuid(),default)).Confirmed);
                                            Assert.False(await InstallationCredentialExport.ExportForCurrentInstallationAsync(owner,tenant,installation,work,activationToken,
                                                "issuer","subject",differentSource,Path.Combine(sshDirectory,"wrong-source.key"),default));
                                        }
                                        var forge=Path.Combine(sshDirectory,"forge");
                                        await File.WriteAllTextAsync(forge,"");
                                        await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Deliver(tenant,recipient));
                                        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_credential_deliveries WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                                        File.Delete(forge);
                                        var drop=Path.Combine(sshDirectory,"drop");
                                        await File.WriteAllTextAsync(drop,"");
                                        await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Deliver(tenant,recipient));
                                        Assert.True(File.Exists(installed));
                                        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_credential_deliveries WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                                        File.Delete(drop);
                                        var replay=Path.Combine(sshDirectory,"replay");
                                        await File.WriteAllTextAsync(replay,"");
                                        await Assert.ThrowsAsync<BootstrapProcessingException>(()=>Deliver(tenant,recipient));
                                        File.Delete(replay);
                                        var delayed=Path.Combine(sshDirectory,"timeout");
                                        await File.WriteAllTextAsync(delayed,"");
                                        var timedOut=Deliver(tenant,recipient);
                                        int? sshPid=null;
                                        for (var attempt=0;attempt<100 && sshPid is null;attempt++)
                                        {
                                            foreach (var processDir in Directory.EnumerateDirectories("/proc"))
                                            {
                                                if (!int.TryParse(Path.GetFileName(processDir),out var pid)) continue;
                                                try
                                                {
                                                    if (File.ReadAllText(Path.Combine(processDir,"comm")).Trim()!="ssh") continue;
                                                    var status=File.ReadAllLines(Path.Combine(processDir,"status"));
                                                    if (!status.Contains($"PPid:\t{Environment.ProcessId}")) continue;
                                                    if (File.ReadAllText(Path.Combine(processDir,"cmdline")).Split('\0').Contains("HostKeyAlias=crm-"+digest)) sshPid=pid;
                                                }
                                                catch (IOException) { /* PID exited during observation. */ }
                                            }
                                            if (sshPid is null) await Task.Delay(25);
                                        }
                                        Assert.NotNull(sshPid);
                                        var unknown=await Assert.ThrowsAsync<BootstrapProcessingException>(()=>timedOut);
                                        Assert.False(Directory.Exists("/proc/"+sshPid));
                                        Assert.Equal("INSTALL_DELIVERY_UNCONFIRMED",unknown.Reason);
                                        Assert.NotEqual(Guid.Empty,unknown.CorrelationId);
                                        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_credential_deliveries WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                                        File.Delete(delayed);
                                        await File.WriteAllTextAsync(hold,"");
                                        var inFlight=Deliver(tenant,recipient);
                                        await WaitForReceiptAsync();
                                        await using (var concurrent=new NpgsqlConnection(db.MigrationConnectionString))
                                        {
                                            await concurrent.OpenAsync();
                                            await Exec(concurrent,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
                                            await Exec(concurrent,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                                        }
                                        File.Delete(hold);
                                        Assert.False(await inFlight);
                                        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_credential_deliveries WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                                        await Exec(owner,"UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                                        await File.WriteAllTextAsync(Path.Combine(sshDirectory,"stderr-flood"),"");
                                        Assert.True(await Deliver(tenant,recipient));
                                        Assert.True(await Deliver(tenant,recipient));
                                        await IndependentReceiverTests.VerifyExportedChallengeAsync(installed,installation,Convert.ToHexStringLower(SHA256.HashData(body)),recovered.Bytes);
                                        await Exec(owner,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                                        Assert.False(await Deliver(tenant,recipient));
                                        return;
                                    }
                                    finally { if (!sshd.HasExited) sshd.Kill(entireProcessTree:true); await sshd.WaitForExitAsync(); }
                                }
                                finally { Directory.Delete(sshDirectory,true); }
                            }
                            if (scenario=="provision" && OperatingSystem.IsLinux())
                            {
                                var issuerIntent=await InstallationIssuerIntentStore.PrepareAsync(owner,tenant,installation,work,activationToken,"issuer","subject","https://issuer.example","fixture","fixture-crm-gate",Guid.NewGuid(),default);
                                Assert.NotNull(issuerIntent); Assert.Equal("prepared",issuerIntent.State); Assert.Equal(generation,issuerIntent.GenerationId);
                                var repeatedIntent=await InstallationIssuerIntentStore.PrepareAsync(owner,tenant,installation,work,activationToken,"issuer","subject","https://issuer.example","fixture","fixture-crm-gate",Guid.NewGuid(),default);
                                Assert.NotNull(repeatedIntent); Assert.Equal(issuerIntent.OperationId,repeatedIntent.OperationId);
                                Assert.Null(await InstallationIssuerIntentStore.PrepareAsync(owner,other,installation,work,activationToken,"issuer","subject","https://issuer.example","fixture","fixture-crm-gate",Guid.NewGuid(),default));
                                Assert.Null(await InstallationIssuerIntentStore.PrepareAsync(owner,tenant,installation,work,activationToken+1,"issuer","subject","https://issuer.example","fixture","fixture-crm-gate",Guid.NewGuid(),default));
                                var deniedIssuerIntent=await Assert.ThrowsAsync<PostgresException>(() => Exec(app,"SELECT count(*) FROM platform.installation_issuer_provision_intents"));
                                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,deniedIssuerIntent.SqlState);
                                var downgradeOptions=new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(db.MigrationConnectionString,
                                    options => options.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options;
                                await using (var downgrade=new PlatformDbContext(downgradeOptions))
                                    await Assert.ThrowsAnyAsync<PostgresException>(() => downgrade.GetService<IMigrator>().MigrateAsync("20261128780000_InstallationUninstallRequestAudit"));
                                await using (var realIssuer=new KeycloakGateFixture())
                                {
                                    // Allow container startup within this isolated fixture's lease.
                                    await Exec(owner,"UPDATE platform.installation_work SET lease_until=clock_timestamp()+interval '5 minutes' WHERE tenant_id=$1 AND id=$2",tenant,work);
                                    await realIssuer.StartAsync(origin,default);
                                    using var issuerClient=KeycloakClientProvision.CreateLoopbackFixture(realIssuer.Endpoint);
                                    Assert.True(await InstallationIssuerIntentStore.AdvanceAsync(owner,tenant,installation,work,activationToken,"issuer","subject",issuerIntent,
                                        "prepared","secret_writing",default,providerPin:await provider.ReadProviderPinAsync(default)));
                                    var missing=await InstallationIssuerProvisioner.ProvisionAsync(owner,tenant,installation,work,activationToken,"issuer","subject",issuerIntent,provider,issuerClient,realIssuer.AdminToken,default);
                                    Assert.Equal(IssuerProvisionResult.RemediationRequired,missing.Result);
                                    Assert.Equal("secret_writing",await Exec(owner,"SELECT state FROM platform.installation_issuer_provision_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,issuerIntent.OperationId));
                                    await Exec(owner,"UPDATE platform.installation_issuer_provision_intents SET state='prepared' WHERE tenant_id=$1 AND operation_id=$2",tenant,issuerIntent.OperationId);
                                    var issuerResult=await InstallationIssuerProvisioner.ProvisionAsync(owner,tenant,installation,work,activationToken,"issuer","subject",issuerIntent,provider,issuerClient,realIssuer.AdminToken,default);
                                    Assert.Equal(IssuerProvisionResult.Disabled,issuerResult.Result);
                                    var repeated=await InstallationIssuerProvisioner.ProvisionAsync(owner,tenant,installation,work,activationToken,"issuer","subject",issuerIntent,provider,issuerClient,realIssuer.AdminToken,default);
                                    Assert.Equal(IssuerProvisionResult.Disabled,repeated.Result);
                                    using var issuerSecret=await provider.ReadExactAsync(new(issuerIntent.OperationId,generation,"issuer-client",issuerIntent.Fingerprint),1,default);
                                    var encoded=Base64Url.EncodeToString(issuerSecret.Bytes.Span);
                                    Assert.NotEqual(HttpStatusCode.OK,await realIssuer.TryClientTokenAsync(KeycloakClientProvision.ClientIdFor(installation,generation,issuerIntent.Audience),encoded,default));
                                    var wrongSecret=RandomNumberGenerator.GetBytes(32);
                                    try
                                    {
                                        Assert.False(await issuerClient.ReconcileDisabledAsync(realIssuer.AdminToken,issuerIntent.Realm,installation,generation,issuerIntent.OperationId,
                                            issuerIntent.Audience,issuerIntent.GateAudience,issuerIntent.Scopes,wrongSecret,issuerIntent.CorrelationId,default));
                                    }
                                    finally { CryptographicOperations.ZeroMemory(wrongSecret); }
                                    await realIssuer.SetFixtureClientFullScopeAsync(issuerIntent.OperationId,true,default);
                                    Assert.False(await issuerClient.ReconcileDisabledAsync(realIssuer.AdminToken,issuerIntent.Realm,installation,generation,issuerIntent.OperationId,
                                        issuerIntent.Audience,issuerIntent.GateAudience,issuerIntent.Scopes,issuerSecret.Bytes,issuerIntent.CorrelationId,default));
                                    var changedProfile=await InstallationIssuerProvisioner.ProvisionAsync(owner,tenant,installation,work,activationToken,"issuer","subject",issuerIntent,provider,issuerClient,realIssuer.AdminToken,default);
                                    Assert.Equal(IssuerProvisionResult.RemediationRequired,changedProfile.Result);
                                    await realIssuer.SetFixtureClientFullScopeAsync(issuerIntent.OperationId,false,default);
                                    await Exec(owner,"UPDATE platform.installation_issuer_provision_intents SET state='client_creating' WHERE tenant_id=$1 AND operation_id=$2",tenant,issuerIntent.OperationId);
                                    var unavailable=await InstallationIssuerProvisioner.ProvisionAsync(owner,tenant,installation,work,activationToken,"issuer","subject",issuerIntent,provider,issuerClient,realIssuer.AdminToken+"x",default);
                                    Assert.Equal(IssuerProvisionResult.RemediationRequired,unavailable.Result);
                                    var recoveredIssuer=await InstallationIssuerProvisioner.ProvisionAsync(owner,tenant,installation,work,activationToken,"issuer","subject",issuerIntent,provider,issuerClient,realIssuer.AdminToken,default);
                                    Assert.Equal(IssuerProvisionResult.Disabled,recoveredIssuer.Result);
                                }
                                var dir=Path.Combine(Path.GetTempPath(),"crm-export-guard-"+Guid.NewGuid().ToString("N"));
                                Directory.CreateDirectory(dir,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
                                var path=Path.Combine(dir,"challenge.key");
                                try
                                {
                                    Assert.False(await InstallationCredentialExport.ExportForCurrentInstallationAsync(owner,other,installation,work,activationToken,"issuer","subject",provider,path,default));
                                    Assert.False(await InstallationCredentialExport.ExportForCurrentInstallationAsync(owner,tenant,installation,work,activationToken+1,"issuer","subject",provider,path,default));
                                    Assert.False(File.Exists(path));
                                    Assert.True(await InstallationCredentialExport.ExportForCurrentInstallationAsync(owner,tenant,installation,work,activationToken,"issuer","subject",provider,path,default));
                                    var exported=await File.ReadAllBytesAsync(path);
                                    try { Assert.True(CryptographicOperations.FixedTimeEquals(recovered.Bytes.Span,exported)); }
                                    finally { CryptographicOperations.ZeroMemory(exported); }
                                    await IndependentReceiverTests.VerifyExportedChallengeAsync(path,installation,Convert.ToHexStringLower(SHA256.HashData(body)),recovered.Bytes);
                                    await Exec(owner,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                                    var revokedPath=Path.Combine(dir,"revoked.key");
                                    Assert.False(await InstallationCredentialExport.ExportForCurrentInstallationAsync(owner,tenant,installation,work,activationToken,"issuer","subject",provider,revokedPath,default));
                                    Assert.False(File.Exists(revokedPath));
                                }
                                finally { Directory.Delete(dir,true); }
                            }
                            if (scenario=="activation-preflight")
                            {
                                var dir=Path.Combine(Path.GetTempPath(),"crm-delivery-fixture-"+Guid.NewGuid().ToString("N"));
                                Directory.CreateDirectory(dir,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
                                var path=Path.Combine(dir,"challenge.key");
                                try
                                {
                                    Assert.True(await InstallationCredentialExport.ExportForCurrentInstallationAsync(owner,tenant,installation,work,activationToken,"issuer","subject",provider,path,default));
                                    challengeKey=await File.ReadAllBytesAsync(path);
                                }
                                finally { Directory.Delete(dir,true); }
                            }
                            // Fixture operator transfers the exported file to its local receiver;
                            // this is not proof of delivery to an independent deployment.
                            if (scenario=="retire" || scenario.StartsWith("activation-preflight",StringComparison.Ordinal) || scenario.StartsWith("activation-permit",StringComparison.Ordinal) || scenario.StartsWith("activation-connector",StringComparison.Ordinal) || scenario.StartsWith("activation-http",StringComparison.Ordinal))
                                Assert.True(await InstallationCredentialDelivery.ConfirmAsync(owner,tenant,installation,work,activationToken,"issuer","subject",operation,generation,1,Guid.NewGuid(),default));
                            if (scenario.StartsWith("activation-preflight",StringComparison.Ordinal))
                            {
                                await Exec(admin,"SET log_parameter_max_length=0; SET log_parameter_max_length_on_error=0");
                                challengeKey ??=recovered.Bytes.ToArray();
                                try
                                {
                                    var activationOptions=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Pooling=false,Options="-c log_parameter_max_length=0 -c log_parameter_max_length_on_error=0" };
                                    await using var connector=new InstallationActivationCapabilityClient(activationOptions.ConnectionString,Dns.GetHostAddressesAsync);
                                    using var http=new InstallationActivationHttpClient(certificate);
                                    if (scenario=="activation-preflight-health-invalid")
                                    {
                                        var error=await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationActivationPreflight.RunAsync(admin,tenant,installation,work,activationToken,"issuer","subject",provider,connector,http,default));
                                        Assert.Equal("INSTALL_HEALTH_UNAVAILABLE",error.Reason);
                                        Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_challenges WHERE tenant_id=$1 AND consumed_at IS NOT NULL",tenant));
                                        return;
                                    }
                                    using var evidence=await InstallationActivationPreflight.RunAsync(admin,tenant,installation,work,activationToken,"issuer","subject",provider,connector,http,default);
                                    Assert.NotNull(evidence);
                                    var target = new InstallationActivationContext(tenant, installation, work, activationToken, "issuer", "subject", generation);
                                    if (scenario=="activation-preflight")
                                    {
                                        await using var mismatch = await admin.BeginTransactionAsync();
                                        foreach (var wrong in new[]
                                        {
                                            target with { Tenant = other }, target with { Installation = Guid.NewGuid() },
                                            target with { Work = Guid.NewGuid() }, target with { LeaseToken = activationToken + 1 },
                                            target with { Issuer = "other" }, target with { Subject = "other" },
                                            target with { Generation = Guid.NewGuid() }
                                        })
                                            Assert.False(await evidence.VerifyAndConsumeAsync(admin, mismatch, wrong, default));
                                        await mismatch.CommitAsync();
                                    }
                                    if (scenario!="activation-preflight")
                                    {
                                        if (scenario=="activation-preflight-policy") await Exec(owner,"SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { origin },new[] { address+"/32" },Guid.NewGuid(),1L);
                                        if (scenario=="activation-preflight-revoked") await Exec(owner,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                                        if (scenario=="activation-preflight-retired") Assert.True(await InstallationCredentialRetirement.RetireAsync(owner,tenant,installation,operation,"issuer","subject",provider,default));
                                        if (scenario=="activation-preflight-health-expired") await Exec(owner,"UPDATE platform.installation_activation_permits SET issued_at=t.n-interval '10 seconds',expires_at=t.n-interval '5 seconds',consumed_at=t.n-interval '9 seconds' FROM (SELECT clock_timestamp() AS n) t WHERE tenant_id=$1 AND kind='health'",tenant);
                                        await using var rejected=await admin.BeginTransactionAsync();
                                        Assert.False(await evidence.VerifyAndConsumeAsync(admin,rejected,target,default)); await rejected.RollbackAsync();
                                        Assert.Equal("activating",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
                                        return;
                                    }
                                    await using (var transaction=await admin.BeginTransactionAsync())
                                    {
                                        Assert.True(await evidence.VerifyAndConsumeAsync(admin,transaction,target,default));
                                        await transaction.RollbackAsync();
                                    }
                                    await using (var transaction=await admin.BeginTransactionAsync())
                                    {
                                        Assert.True(await evidence.VerifyAndConsumeAsync(admin,transaction,target,default));
                                        await transaction.CommitAsync();
                                    }
                                    await using (var transaction=await admin.BeginTransactionAsync())
                                    {
                                        Assert.False(await evidence.VerifyAndConsumeAsync(admin,transaction,target,default));
                                        await transaction.RollbackAsync();
                                    }
                                    Assert.Equal("activating",await Exec(owner,"SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
                                    // Fixture setup only: the real guarded activation transition is separate.
                                    await Exec(owner,"UPDATE platform.installations SET phase='active',active_generation_id=$3,last_health_at=clock_timestamp() WHERE tenant_id=$1 AND id=$2",tenant,installation,generation);
                                    await using (var transaction=await admin.BeginTransactionAsync())
                                    {
                                        var active=await InstallationActiveActionProofReader.ReadAsync(admin,transaction,tenant,installation,generation,default);
                                        Assert.NotNull(active); Assert.Equal(generation,active.GenerationId);
                                        await transaction.RollbackAsync();
                                    }
                                    await using (var transaction=await admin.BeginTransactionAsync())
                                    {
                                        Assert.Null(await InstallationActiveActionProofReader.ReadAsync(admin,transaction,tenant,installation,Guid.NewGuid(),default));
                                        await transaction.RollbackAsync();
                                    }
                                    await using (var transaction=await admin.BeginTransactionAsync())
                                    {
                                        Assert.Null(await InstallationActiveActionProofReader.ReadAsync(admin,transaction,Guid.NewGuid(),installation,generation,default));
                                        await transaction.RollbackAsync();
                                    }
                                    await Exec(owner,"UPDATE platform.installation_credential_intents SET state='vault_retiring' WHERE tenant_id=$1 AND operation_id=$2",tenant,operation);
                                    await using (var transaction=await admin.BeginTransactionAsync())
                                    {
                                        Assert.Null(await InstallationActiveActionProofReader.ReadAsync(admin,transaction,tenant,installation,generation,default));
                                        await transaction.RollbackAsync();
                                    }
                                    await Exec(owner,"UPDATE platform.installation_credential_intents SET state='stored' WHERE tenant_id=$1 AND operation_id=$2",tenant,operation);
                                    using var jwtRsa=RSA.Create(2048); var jwtKey=new RsaSecurityKey(jwtRsa) { KeyId="gate-fixture" };
                                    const string gateIssuer="https://issuer.example/realms/fixture",gateClient="gate-fixture-client",gateScope="demo.actions.invoke";
                                    var tokenPayload=JsonSerializer.Serialize(new { iss=gateIssuer,aud=origin,typ="Bearer",client_id=gateClient,exp=DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds(),scope=gateScope });
                                    var rawToken=new JsonWebTokenHandler().CreateToken(tokenPayload,new SigningCredentials(jwtKey,SecurityAlgorithms.RsaSha256));
                                    var verified=await IntegrationActionTokenValidator.ValidateAsync(rawToken,gateIssuer,origin,[jwtKey],[SecurityAlgorithms.RsaSha256]); Assert.NotNull(verified);
                                    gateIntrospection=JsonSerializer.SerializeToUtf8Bytes(new { active=true,iss=gateIssuer,aud=origin,client_id=gateClient,exp=verified.ExpiresAt.ToUnixTimeSeconds(),scope=gateScope });
                                    var receiver=Guid.NewGuid(); var gateCheck=Guid.NewGuid();
                                    var gateInput=new AuthorizationGateInput(gateCheck,Guid.NewGuid(),"demo.echo.v1",new Uri(origin+"/api/v1/actions/echo"),new string('a',64),rawToken);
                                    using var receiverKey=RSA.Create(2048);
                                    var receiverRequest=new CertificateRequest("CN=receiver-fixture",receiverKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
                                    receiverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
                                    receiverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,true));
                                    receiverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.2") },true));
                                    using var receiverLeaf=receiverRequest.Create(certificate,DateTimeOffset.UtcNow.AddSeconds(-30),DateTimeOffset.UtcNow.AddMinutes(30),RandomNumberGenerator.GetBytes(16));
                                    using var receiverCert=receiverLeaf.CopyWithPrivateKey(receiverKey);
                                    var peer=IntegrationReceiverCertificateVerifier.VerifyFixtureChain(receiverCert,[certificate],DateTimeOffset.UtcNow); Assert.NotNull(peer);
                                    var receiverSnapshot=JsonSerializer.SerializeToUtf8Bytes(new {
                                        receivers=new[] { new { id=receiver,certificateSha256=peer.CertificateSha256,status="active" } },
                                        bindings=new[] { new { issuer=gateIssuer,clientId=gateClient,audience=origin,receiverId=receiver,tenantId=tenant,installationId=installation,generationId=generation,scopes=new[] { gateScope },status="active" } }
                                    });
                                    Assert.Equal(1L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,receiverSnapshot,0,Guid.NewGuid(),default));
                                    var issuerClientUuid=Guid.NewGuid();
                                    var bindingDirectory=Path.Combine(Path.GetTempPath(),"crm-issuer-binding-"+Guid.NewGuid().ToString("N"));
                                    Directory.CreateDirectory(bindingDirectory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
                                    var bindingPath=Path.Combine(bindingDirectory,"binding.json");
                                    try
                                    {
                                        await File.WriteAllTextAsync(bindingPath,JsonSerializer.Serialize(new { tenant,installation,generation,issuer=gateIssuer,clientId=gateClient,audience=origin,adminOrigin="https://issuer.example",realm="fixture",clientUuid=issuerClientUuid }));
                                        File.SetUnixFileMode(bindingPath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
                                        var registered=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--issuer-binding",bindingPath]);
                                        Assert.Equal(0,registered.ExitCode);
                                        var untrusted=await MigratorProcess.RunAsync(db.ApplicationConnectionString,db.ApplicationRole,arguments:["--issuer-binding",bindingPath]);
                                        Assert.NotEqual(0,untrusted.ExitCode);
                                        File.SetUnixFileMode(bindingPath,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead);
                                        var exposed=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--issuer-binding",bindingPath]);
                                        Assert.NotEqual(0,exposed.ExitCode);
                                    }
                                    finally { Directory.Delete(bindingDirectory,true); }
                                    Assert.True(await InstallationIssuerBinding.RegisterAsync(owner,tenant,installation,generation,gateIssuer,gateClient,origin,"https://issuer.example","fixture",issuerClientUuid,Guid.NewGuid(),default));
                                    Assert.True(await InstallationIssuerBinding.RegisterAsync(owner,tenant,installation,generation,gateIssuer,gateClient,origin,"https://issuer.example","fixture",issuerClientUuid,Guid.NewGuid(),default));
                                    Assert.False(await InstallationIssuerBinding.RegisterAsync(owner,tenant,installation,generation,gateIssuer,gateClient,origin,"https://issuer.example","fixture",Guid.NewGuid(),Guid.NewGuid(),default));
                                    Assert.False(await InstallationIssuerBinding.RegisterAsync(owner,tenant,installation,Guid.NewGuid(),gateIssuer,gateClient,origin,"https://issuer.example","fixture",issuerClientUuid,Guid.NewGuid(),default));
                                    var immutableUpdate=await Assert.ThrowsAsync<PostgresException>(() => Exec(owner,"UPDATE platform.installation_issuer_bindings SET client_uuid=$3 WHERE tenant_id=$1 AND installation_id=$2",tenant,installation,Guid.NewGuid()));
                                    Assert.Equal(PostgresErrorCodes.CheckViolation,immutableUpdate.SqlState);
                                    var immutableDelete=await Assert.ThrowsAsync<PostgresException>(() => Exec(owner,"DELETE FROM platform.installation_issuer_bindings WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
                                    Assert.Equal(PostgresErrorCodes.CheckViolation,immutableDelete.SqlState);
                                    var gateRole="gate_"+Guid.NewGuid().ToString("N"); var gatePassword=Guid.NewGuid().ToString("N");
                                    await Exec(admin,$"CREATE ROLE {PostgresFixture.Quote(gateRole)} LOGIN PASSWORD '{gatePassword}' NOSUPERUSER NOBYPASSRLS");
                                    await Exec(admin,$"GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(gateRole)}");
                                    await Exec(admin,$"ALTER ROLE {PostgresFixture.Quote(gateRole)} SET log_parameter_max_length='0'; ALTER ROLE {PostgresFixture.Quote(gateRole)} SET log_parameter_max_length_on_error='0'");
                                    await DatabaseRoleGrants.ApplyIntegrationGateRuntimeAsync(owner,gateRole,db.ApplicationRole,default);
                                    var gateConnection=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=gateRole,Password=gatePassword,Pooling=false };
                                    await using var gateDb=new NpgsqlConnection(gateConnection.ConnectionString); await gateDb.OpenAsync();
                                    await DatabaseRoleGrants.ValidateIntegrationGateRuntimeSelfAsync(gateDb,gateRole,db.ApplicationRole,default);
                                    var replay=await provider.ReserveAuthorizationCheckWithTimeAsync(receiver,gateCheck,default); Assert.NotNull(replay);
                                    using var liveClient=new IntegrationIntrospectionClient(new Uri(origin+"/introspect"),[origin],[System.Net.IPNetwork.Parse(address+"/32")],Dns.GetHostAddressesAsync,certificate);
                                    using var liveGate=await IntegrationIntrospectionEvidence.ObtainAsync(liveClient,gateInput,verified,receiver,1,"introspection-fixture","secret-fixture"u8.ToArray(),Guid.NewGuid(),default); Assert.NotNull(liveGate);
                                    var mapped=new ResolvedIntegrationReceiver(1,receiver,tenant,installation,generation,[gateScope],peer.ExpiresAt);
                                    await using (var transaction=await gateDb.BeginTransactionAsync())
                                    {
                                        Assert.Null(await IntegrationAuthorizationReservation.ReserveForActiveInstallationAsync(gateDb,transaction,mapped,peer,gateInput with { ActionId="demo.other.v1" },verified,replay,liveGate,Guid.NewGuid(),default));
                                        Assert.Null(await IntegrationAuthorizationReservation.ReserveForActiveInstallationAsync(gateDb,transaction,mapped with { GenerationId=Guid.NewGuid() },peer,gateInput,verified,replay,liveGate,Guid.NewGuid(),default));
                                        Assert.Null(await IntegrationAuthorizationReservation.ReserveForActiveInstallationAsync(gateDb,transaction,mapped with { TenantId=other },peer,gateInput,verified,replay,liveGate,Guid.NewGuid(),default));
                                        await transaction.RollbackAsync();
                                    }
                                    var gateResult=await IntegrationAuthorizationDecision.CommitAsync(gateDb,mapped,peer,gateInput,verified,replay,liveGate,Guid.NewGuid(),default);
                                    Assert.NotNull(gateResult); Assert.True(gateResult.ExpiresAt>DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                                    Assert.True(gateResult.ExpiresAt<=verified.ExpiresAt.ToUnixTimeSeconds());
                                    Assert.True(liveGate.IsFreshForCommit); Assert.True(replay.IsFreshForCommit(DateTimeOffset.UtcNow));
                                    var uncertainOptions=new NpgsqlConnectionStringBuilder(gateConnection.ConnectionString) { SslMode=SslMode.Disable,Pooling=false };
                                    await using (var gateProxy=await PostgresCommitDropProxy.StartAsync(uncertainOptions.Host,uncertainOptions.Port))
                                    {
                                        uncertainOptions.Host="127.0.0.1"; uncertainOptions.Port=gateProxy.Port;
                                        await using var uncertainGate=new NpgsqlConnection(uncertainOptions.ConnectionString); await uncertainGate.OpenAsync();
                                        var retryInput=gateInput with { CheckId=Guid.NewGuid() };
                                        var retryReplay=await provider.ReserveAuthorizationCheckWithTimeAsync(receiver,retryInput.CheckId,default); Assert.NotNull(retryReplay);
                                        using var retryLive=await IntegrationIntrospectionEvidence.ObtainAsync(liveClient,retryInput,verified,receiver,1,"introspection-fixture","secret-fixture"u8.ToArray(),Guid.NewGuid(),default); Assert.NotNull(retryLive);
                                        var uncertainCorrelation=Guid.NewGuid(); gateProxy.DropNextCommitAcknowledgement();
                                        var failure=await Assert.ThrowsAsync<IntegrationAuthorizationDecisionException>(() => IntegrationAuthorizationDecision.CommitAsync(uncertainGate,mapped,peer,retryInput,verified,retryReplay,retryLive,uncertainCorrelation,default));
                                        Assert.True(gateProxy.DroppedCommit); Assert.Equal(uncertainCorrelation,failure.CorrelationId); Assert.DoesNotContain(rawToken,failure.ToString());
                                        Assert.Null(await provider.ReserveAuthorizationCheckWithTimeAsync(receiver,retryInput.CheckId,default));
                                    }
                                    var slowOptions=new NpgsqlConnectionStringBuilder(gateConnection.ConnectionString) { SslMode=SslMode.Disable,Pooling=false };
                                    await using (var slowProxy=await PostgresCommitDropProxy.StartAsync(slowOptions.Host,slowOptions.Port))
                                    {
                                        slowOptions.Host="127.0.0.1"; slowOptions.Port=slowProxy.Port;
                                        await using var slowGate=new NpgsqlConnection(slowOptions.ConnectionString); await slowGate.OpenAsync();
                                        var slowInput=gateInput with { CheckId=Guid.NewGuid() };
                                        var slowReplay=await provider.ReserveAuthorizationCheckWithTimeAsync(receiver,slowInput.CheckId,default); Assert.NotNull(slowReplay);
                                        using var slowLive=await IntegrationIntrospectionEvidence.ObtainAsync(liveClient,slowInput,verified,receiver,1,"introspection-fixture","secret-fixture"u8.ToArray(),Guid.NewGuid(),default); Assert.NotNull(slowLive);
                                        slowProxy.DelayNextCommitAcknowledgement(3500);
                                        Assert.Null(await IntegrationAuthorizationDecision.CommitAsync(slowGate,mapped,peer,slowInput,verified,slowReplay,slowLive,Guid.NewGuid(),default));
                                        Assert.Null(await provider.ReserveAuthorizationCheckWithTimeAsync(receiver,slowInput.CheckId,default));
                                    }
                                    if (pairedReplay)
                                    {
                                        await PairedVaultGateTest.CheckAsync(vault,receiver,tenant,gateInput,receiverCert,owner,
                                            (primary,reserve)=>IntegrationGateRuntime.CreateFixture(gateConnection.ConnectionString,gateRole,
                                                db.ApplicationRole,gateIssuer,origin,[jwtKey],[SecurityAlgorithms.RsaSha256],liveClient,
                                                "introspection-fixture","secret-fixture"u8.ToArray(),primary,
                                                actual=>IntegrationReceiverCertificateVerifier.VerifyFixtureChain(actual,[certificate],DateTimeOffset.UtcNow),
                                                ()=>true,fixtureReservation:reserve));
                                        return;
                                    }
                                    using (var runtime=IntegrationGateRuntime.CreateFixture(gateConnection.ConnectionString,gateRole,db.ApplicationRole,gateIssuer,origin,[jwtKey],[SecurityAlgorithms.RsaSha256],
                                        liveClient,"introspection-fixture","secret-fixture"u8.ToArray(),provider,actual => IntegrationReceiverCertificateVerifier.VerifyFixtureChain(actual,[certificate],DateTimeOffset.UtcNow),() => true))
                                    {
                                        var runtimeInput=gateInput with { CheckId=Guid.NewGuid() };
                                        var runtimeResult=await runtime.CheckAsync(receiverCert,runtimeInput,Guid.NewGuid(),default);
                                        Assert.NotNull(runtimeResult); Assert.Equal(runtimeInput.CheckId,runtimeResult.CheckId);
                                        Assert.Null(await runtime.CheckAsync(receiverCert,runtimeInput,Guid.NewGuid(),default));
                                        Assert.Null(await runtime.CheckAsync(receiverCert,runtimeInput with { CheckId=Guid.NewGuid(),Token=rawToken+"x" },Guid.NewGuid(),default));
                                        var unsafePolicyInput=gateInput with { CheckId=Guid.NewGuid() };
                                        using (var unsafePolicy=IntegrationGateRuntime.CreateFixture(gateConnection.ConnectionString,gateRole,db.ApplicationRole,gateIssuer,origin,[jwtKey],[SecurityAlgorithms.RsaSha256],
                                            liveClient,"introspection-fixture","secret-fixture"u8.ToArray(),provider,actual => IntegrationReceiverCertificateVerifier.VerifyFixtureChain(actual,[certificate],DateTimeOffset.UtcNow),() => true,
                                            replayPolicy:(_,_,_) => Task.FromResult(false)))
                                        {
                                            await Assert.ThrowsAsync<IntegrationAuthorizationDecisionException>(() => unsafePolicy.CheckAsync(receiverCert,unsafePolicyInput,Guid.NewGuid(),default));
                                            Assert.NotNull(await provider.ReserveAuthorizationCheckWithTimeAsync(receiver,unsafePolicyInput.CheckId,default));
                                        }
                                        var barrierCalls=0; var fencedInput=gateInput with { CheckId=Guid.NewGuid() }; var recoveryEpoch=Guid.NewGuid();
                                        await vault.SetRecoveryBarrierAsync(recoveryEpoch,"open");
                                        using var recoveryReader=new VaultKv2SecretStore(vault.Endpoint,"fixture",await vault.CreateRecoveryReaderAsync(),allowInsecureLoopback:true);
                                        using (var fenced=IntegrationGateRuntime.CreateFixture(gateConnection.ConnectionString,gateRole,db.ApplicationRole,gateIssuer,origin,[jwtKey],[SecurityAlgorithms.RsaSha256],
                                            liveClient,"introspection-fixture","secret-fixture"u8.ToArray(),provider,actual => IntegrationReceiverCertificateVerifier.VerifyFixtureChain(actual,[certificate],DateTimeOffset.UtcNow),() => true,
                                            recoveryBarrier:async ct => {
                                                if (Interlocked.Increment(ref barrierCalls)==2) await vault.SetRecoveryBarrierAsync(recoveryEpoch,"blocked");
                                                return await recoveryReader.RecoveryBarrierMatchesAsync(recoveryEpoch,1,ct);
                                            }))
                                        {
                                            await Assert.ThrowsAsync<IntegrationAuthorizationDecisionException>(() => fenced.CheckAsync(receiverCert,fencedInput,Guid.NewGuid(),default));
                                            Assert.Equal(2,barrierCalls);
                                            Assert.Null(await provider.ReserveAuthorizationCheckWithTimeAsync(receiver,fencedInput.CheckId,default));
                                        }
                                        var gateBuilder=WebApplication.CreateBuilder(); gateBuilder.Logging.ClearProviders(); gateBuilder.Services.AddSingleton<IIntegrationGateRuntime>(runtime);
                                        gateBuilder.WebHost.ConfigureKestrel(host => host.Listen(IPAddress.Loopback,0,listen => listen.UseHttps(https => {
                                            https.ServerCertificate=certificate; https.ClientCertificateMode=ClientCertificateMode.AllowCertificate; https.ClientCertificateValidation=(_,_,_) => true;
                                        })));
                                        await using (var gateServer=gateBuilder.Build())
                                        {
                                            gateServer.MapIntegrationAuthorizationGate(); await gateServer.StartAsync();
                                            using var handler=new HttpClientHandler { UseProxy=false,ServerCertificateCustomValidationCallback=(_,_,_,_) => true };
                                            handler.ClientCertificates.Add(receiverCert);
                                            using var httpGate=new HttpClient(handler) { BaseAddress=new Uri(gateServer.Urls.Single()) };
                                            var httpCheck=Guid.NewGuid();
                                            var httpBody=JsonSerializer.Serialize(new { checkId=httpCheck,actionRunId=gateInput.ActionRunId,actionId=gateInput.ActionId,actionEndpoint=gateInput.ActionEndpoint.OriginalString,requestHash=gateInput.RequestHash,token=rawToken });
                                            using var firstCheck=await httpGate.PostAsync("/api/v1/integrations/authorization-checks",new StringContent(httpBody,Encoding.UTF8,"application/json"));
                                            Assert.Equal(HttpStatusCode.OK,firstCheck.StatusCode); using var firstDecision=JsonDocument.Parse(await firstCheck.Content.ReadAsStringAsync());
                                            Assert.Equal("allow",firstDecision.RootElement.GetProperty("decision").GetString()); Assert.Equal(httpCheck,firstDecision.RootElement.GetProperty("checkId").GetGuid());
                                            using var duplicateCheck=await httpGate.PostAsync("/api/v1/integrations/authorization-checks",new StringContent(httpBody,Encoding.UTF8,"application/json"));
                                            Assert.Equal(HttpStatusCode.OK,duplicateCheck.StatusCode); using var duplicateDecision=JsonDocument.Parse(await duplicateCheck.Content.ReadAsStringAsync());
                                            Assert.Equal("deny",duplicateDecision.RootElement.GetProperty("decision").GetString());
                                            using var rogueKey=RSA.Create(2048);
                                            var rogueRequest=new CertificateRequest("CN=untrusted-receiver",rogueKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
                                            rogueRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
                                            rogueRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,true));
                                            rogueRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.2") },true));
                                            using var rogueCert=rogueRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(30));
                                            using var rogueHandler=new HttpClientHandler { UseProxy=false,ServerCertificateCustomValidationCallback=(_,_,_,_) => true };
                                            rogueHandler.ClientCertificates.Add(rogueCert);
                                            using var rogueClient=new HttpClient(rogueHandler) { BaseAddress=new Uri(gateServer.Urls.Single()) };
                                            using var rogueCheck=await rogueClient.PostAsync("/api/v1/integrations/authorization-checks",new StringContent(httpBody,Encoding.UTF8,"application/json"));
                                            Assert.Equal(HttpStatusCode.OK,rogueCheck.StatusCode); using var rogueDecision=JsonDocument.Parse(await rogueCheck.Content.ReadAsStringAsync());
                                            Assert.Equal("deny",rogueDecision.RootElement.GetProperty("decision").GetString());
                                            await IndependentReceiverGateTests.ExerciseRealGateAsync(gateServer.Urls.Single(),certificate,receiverCert,jwtRsa,"gate-fixture",gateIssuer,origin,gateClient,
                                                installation,Convert.ToHexStringLower(SHA256.HashData(body)),rawToken,
                                                () => { gateIntrospection=JsonSerializer.SerializeToUtf8Bytes(new { active=false }); return Task.CompletedTask; },
                                                () => gateServer.StopAsync(),default);
                                            gateIntrospection=JsonSerializer.SerializeToUtf8Bytes(new { active=true,iss=gateIssuer,aud=origin,client_id=gateClient,exp=verified.ExpiresAt.ToUnixTimeSeconds(),scope=gateScope });
                                        }
                                        await Exec(admin,$"ALTER ROLE {PostgresFixture.Quote(gateRole)} SET log_parameter_max_length='32'");
                                        await Assert.ThrowsAsync<IntegrationAuthorizationDecisionException>(() => runtime.CheckAsync(receiverCert,runtimeInput with { CheckId=Guid.NewGuid() },Guid.NewGuid(),default));
                                        await Exec(admin,$"ALTER ROLE {PostgresFixture.Quote(gateRole)} SET log_parameter_max_length='0'");
                                    }
                                    var freshnessChecks=0;
                                    using (var staleRuntime=IntegrationGateRuntime.CreateFixture(gateConnection.ConnectionString,gateRole,db.ApplicationRole,gateIssuer,origin,[jwtKey],[SecurityAlgorithms.RsaSha256],
                                        liveClient,"introspection-fixture","secret-fixture"u8.ToArray(),provider,_ => peer,() => Interlocked.Increment(ref freshnessChecks)<6))
                                    {
                                        var staleInput=gateInput with { CheckId=Guid.NewGuid() };
                                        Assert.Null(await staleRuntime.CheckAsync(receiverCert,staleInput,Guid.NewGuid(),default));
                                        Assert.Null(await provider.ReserveAuthorizationCheckWithTimeAsync(receiver,staleInput.CheckId,default));
                                    }
                                    byte[] Jwks(RSA rsa)
                                    {
                                        var publicKey=rsa.ExportParameters(false);
                                        return JsonSerializer.SerializeToUtf8Bytes(new { keys=new[] { new { kty="RSA",kid="gate-fixture",alg="RS256",use="sig",n=Base64UrlEncoder.Encode(publicKey.Modulus),e=Base64UrlEncoder.Encode(publicKey.Exponent) } } });
                                    }
                                    gateJwks=Jwks(jwtRsa);
                                    using var keyClient=new IntegrationJwksClient(new Uri(origin+"/jwks"),[origin],[System.Net.IPNetwork.Parse(address+"/32")],Dns.GetHostAddressesAsync,certificate);
                                    using (var rotatingRuntime=IntegrationGateRuntime.CreateFixtureWithJwks(gateConnection.ConnectionString,gateRole,db.ApplicationRole,gateIssuer,origin,keyClient,
                                        liveClient,"introspection-fixture","secret-fixture"u8.ToArray(),provider,actual => IntegrationReceiverCertificateVerifier.VerifyFixtureChain(actual,[certificate],DateTimeOffset.UtcNow),() => true))
                                    {
                                        Assert.NotNull(await rotatingRuntime.CheckAsync(receiverCert,gateInput with { CheckId=Guid.NewGuid() },Guid.NewGuid(),default));
                                        using var nextRsa=RSA.Create(2048); gateJwks=Jwks(nextRsa);
                                        Assert.Null(await rotatingRuntime.CheckAsync(receiverCert,gateInput with { CheckId=Guid.NewGuid() },Guid.NewGuid(),default));
                                        var nextToken=new JsonWebTokenHandler().CreateToken(tokenPayload,new SigningCredentials(new RsaSecurityKey(nextRsa) { KeyId="gate-fixture" },SecurityAlgorithms.RsaSha256));
                                        Assert.NotNull(await rotatingRuntime.CheckAsync(receiverCert,gateInput with { CheckId=Guid.NewGuid(),Token=nextToken },Guid.NewGuid(),default));
                                    }
                                    await using (var keycloak=new KeycloakGateFixture())
                                    {
                                        await keycloak.StartAsync(origin,default);
                                        var actualKey=new RsaSecurityKey(keycloak.PublicKey) { KeyId=keycloak.KeyId };
                                        var keycloakToken=await IntegrationActionTokenValidator.ValidateAsync(keycloak.Token,KeycloakGateFixture.Issuer,origin,[actualKey],[SecurityAlgorithms.RsaSha256]);
                                        Assert.NotNull(keycloakToken); Assert.Contains(gateScope,keycloakToken.Scopes);
                                        var keycloakSnapshot=JsonSerializer.SerializeToUtf8Bytes(new {
                                            receivers=new[] { new { id=receiver,certificateSha256=peer.CertificateSha256,status="active" } },
                                            bindings=new[] { new { issuer=KeycloakGateFixture.Issuer,clientId=KeycloakGateFixture.ClientId,audience=origin,receiverId=receiver,tenantId=tenant,installationId=installation,generationId=generation,scopes=new[] { gateScope },status="active" } }
                                        });
                                        Assert.Equal(2L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,keycloakSnapshot,1,Guid.NewGuid(),default));
                                        var introspectionSecret=Encoding.UTF8.GetBytes(keycloak.GateSecret);
                                        try
                                        {
                                            liveIssuer=keycloak;
                                            using var realRuntime=IntegrationGateRuntime.CreateFixture(gateConnection.ConnectionString,gateRole,db.ApplicationRole,KeycloakGateFixture.Issuer,origin,[actualKey],[SecurityAlgorithms.RsaSha256],
                                                liveClient,KeycloakGateFixture.GateClientId,introspectionSecret,provider,actual => IntegrationReceiverCertificateVerifier.VerifyFixtureChain(actual,[certificate],DateTimeOffset.UtcNow),() => true);
                                            var actualBuilder=WebApplication.CreateBuilder(); actualBuilder.Logging.ClearProviders(); actualBuilder.Services.AddSingleton<IIntegrationGateRuntime>(realRuntime);
                                            actualBuilder.WebHost.ConfigureKestrel(host => host.Listen(IPAddress.Loopback,0,listen => listen.UseHttps(https => {
                                                https.ServerCertificate=certificate; https.ClientCertificateMode=ClientCertificateMode.AllowCertificate; https.ClientCertificateValidation=(_,_,_) => true;
                                            })));
                                            await using var actualServer=actualBuilder.Build(); actualServer.MapIntegrationAuthorizationGate(); await actualServer.StartAsync();
                                            await IndependentReceiverGateTests.ExerciseRealGateAsync(actualServer.Urls.Single(),certificate,receiverCert,keycloak.PublicKey,keycloak.KeyId,
                                                KeycloakGateFixture.Issuer,origin,KeycloakGateFixture.ClientId,installation,Convert.ToHexStringLower(SHA256.HashData(body)),keycloak.Token,
                                                () => keycloak.RevokeAsync(default),() => actualServer.StopAsync(),default);
                                        }
                                        finally { liveIssuer=null; CryptographicOperations.ZeroMemory(introspectionSecret); }
                                    }
                                    Assert.Equal(3L,await IntegrationReceiverTrustStore.ReplaceAsync(owner,receiverSnapshot,2,Guid.NewGuid(),default));
                                    Assert.True(await InstallationIssuerBinding.RegisterAsync(owner,tenant,installation,generation,gateIssuer,gateClient,origin,"https://issuer.example","fixture",issuerClientUuid,Guid.NewGuid(),default));
                                    await Exec(owner,"UPDATE platform.installations SET phase='activating',active_generation_id=NULL,last_health_at=NULL WHERE tenant_id=$1 AND id=$2",tenant,installation);
                                }
                                finally { CryptographicOperations.ZeroMemory(challengeKey); challengeKey=null; }
                            }
                            if (scenario=="activation-delivery-revoked")
                            {
                                await Exec(owner,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                                Assert.False(await InstallationCredentialDelivery.ConfirmAsync(owner,tenant,installation,work,activationToken,"issuer","subject",operation,generation,1,Guid.NewGuid(),default));
                                Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_credential_deliveries WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                            }
                            if (scenario=="activation-delivery-audit-failure")
                            {
                                await Exec(owner,"CREATE FUNCTION audit.test_fail_credential_delivery() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.action='installation.credential_delivered' THEN RAISE EXCEPTION 'injected'; END IF; RETURN NEW; END $$");
                                await Exec(owner,"CREATE TRIGGER test_fail_credential_delivery BEFORE INSERT ON audit.entries FOR EACH ROW EXECUTE FUNCTION audit.test_fail_credential_delivery()");
                                await Assert.ThrowsAsync<PostgresException>(() => InstallationCredentialDelivery.ConfirmAsync(owner,tenant,installation,work,activationToken,"issuer","subject",operation,generation,1,Guid.NewGuid(),default));
                                Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM platform.installation_credential_deliveries WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                            }
                            if (scenario=="activation-delivery-commit-unknown")
                            {
                                var settings=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString) { SslMode=SslMode.Disable,Pooling=false };
                                await using var proxy=await PostgresCommitDropProxy.StartAsync(settings.Host,settings.Port);
                                settings.Host="127.0.0.1"; settings.Port=proxy.Port;
                                await using var uncertain=new NpgsqlConnection(settings.ConnectionString); await uncertain.OpenAsync();
                                var correlationId=Guid.NewGuid(); proxy.DropNextCommitAcknowledgement();
                                var error=await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationCredentialDelivery.ConfirmAsync(uncertain,tenant,installation,work,activationToken,"issuer","subject",operation,generation,1,correlationId,default));
                                Assert.Equal("INSTALL_COMMIT_UNKNOWN",error.Reason); Assert.Equal(correlationId,error.CorrelationId); Assert.True(proxy.DroppedCommit);
                                Assert.True(await InstallationCredentialDelivery.ConfirmAsync(owner,tenant,installation,work,activationToken,"issuer","subject",operation,generation,1,Guid.NewGuid(),default));
                                Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.credential_delivered'",tenant,installation));
                            }
                            if (scenario=="activation-delivery")
                            {
                                await Exec(admin,"SET log_parameter_max_length=0; SET log_parameter_max_length_on_error=0");
                                Assert.Null(await InstallationChallengeIssuer.IssueAsync(admin,tenant,installation,work,activationToken,"issuer","subject",generation,default));
                                await using (var beforeDelivery=await admin.BeginTransactionAsync())
                                {
                                    Assert.Null(await InstallationActivationPermitIssuer.IssueAsync(admin,beforeDelivery,tenant,installation,work,activationToken,"issuer","subject","challenge",Guid.NewGuid(),SHA256.HashData(RandomNumberGenerator.GetBytes(32)),default));
                                    await beforeDelivery.RollbackAsync();
                                }
                                Assert.False(await InstallationCredentialDelivery.ConfirmAsync(owner,tenant,installation,work,activationToken,"issuer","subject",operation,generation,2,Guid.NewGuid(),default));
                                var correlationId=Guid.NewGuid();
                                Assert.True(await InstallationCredentialDelivery.ConfirmAsync(owner,tenant,installation,work,activationToken,"issuer","subject",operation,generation,1,correlationId,default));
                                Assert.True(await InstallationCredentialDelivery.ConfirmAsync(owner,tenant,installation,work,activationToken,"issuer","subject",operation,generation,1,Guid.NewGuid(),default));
                                Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM platform.installation_credential_deliveries WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                                Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.credential_delivered'",tenant,installation));
                                Assert.NotNull(await InstallationChallengeIssuer.IssueAsync(admin,tenant,installation,work,activationToken,"issuer","subject",generation,default));
                                var deniedDelivery=await Assert.ThrowsAsync<PostgresException>(() => Exec(app,"SELECT count(*) FROM platform.installation_credential_deliveries"));
                                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,deniedDelivery.SqlState);
                            }
                            if (scenario.StartsWith("activation-http",StringComparison.Ordinal))
                            {
                                await Exec(admin,"SET log_parameter_max_length=0; SET log_parameter_max_length_on_error=0");
                                var issued=await InstallationChallengeIssuer.IssueAsync(admin,tenant,installation,work,activationToken,"issuer","subject",generation,default);
                                Assert.NotNull(issued);
                                var sourcePath=$"/modules/{issued.ModuleId}/installations/{installation:D}";
                                var framed=$"crm-install-challenge-v1\nPOST\n/.well-known/crm-installation-challenge\n{issued.ChallengeId:D}\n{installation:D}\n{issued.ManifestHash}\n{sourcePath}\n{issued.Nonce}\n{issued.ExpiresAt}\n";
                                var mac=Base64Url.EncodeToString(HMACSHA256.HashData(recovered.Bytes.Span,Encoding.ASCII.GetBytes(framed)));
                                challengeResponse=JsonSerializer.SerializeToUtf8Bytes(new { challengeId=issued.ChallengeId.ToString("D"),installationId=installation.ToString("D"),manifestHash=issued.ManifestHash,source=sourcePath,nonce=issued.Nonce,expiresAt=issued.ExpiresAt,signature=mac });
                                var activationOptions=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Pooling=false,Options="-c log_parameter_max_length=0 -c log_parameter_max_length_on_error=0" };
                                await using var connector=new InstallationActivationCapabilityClient(activationOptions.ConnectionString,Dns.GetHostAddressesAsync);
                                using var http=new InstallationActivationHttpClient(scenario=="activation-http-untrusted" ? null : certificate);
                                using var challengePermit=await connector.IssueAsync(tenant,installation,work,activationToken,"issuer","subject","challenge",Guid.NewGuid(),default);
                                if (scenario is "activation-http-redirect" or "activation-http-invalid" or "activation-http-duplicate-type" or "activation-http-oversized" or "activation-http-untrusted")
                                {
                                    var error=await Assert.ThrowsAsync<BootstrapProcessingException>(() => http.ChallengeAsync(connector,challengePermit,issued,default));
                                    Assert.Equal("INSTALL_CHALLENGE_UNAVAILABLE",error.Reason); Assert.NotEqual(Guid.Empty,error.CorrelationId);
                                    Assert.DoesNotContain("/redirected",requests);
                                    Assert.True(challengePermit.SecretDiscarded); return;
                                }
                                using var challengeResult=await http.ChallengeAsync(connector,challengePermit,issued,default);
                                var expectedRequest=InstallationChallengeRequest.Serialize(issued);
                                try { Assert.True(challengeRequest is not null && CryptographicOperations.FixedTimeEquals(expectedRequest,challengeRequest)); }
                                finally { CryptographicOperations.ZeroMemory(expectedRequest); if (challengeRequest is not null) CryptographicOperations.ZeroMemory(challengeRequest); }
                                await using (var consume=await owner.BeginTransactionAsync())
                                {
                                    Assert.True(await InstallationChallengeConsumer.VerifyAndConsumeAsync(owner,consume,tenant,installation,work,activationToken,"issuer","subject",generation,issued,challengeResult.Bytes,recovered.Bytes,default));
                                    await consume.CommitAsync();
                                }
                                using var healthPermit=await connector.IssueAsync(tenant,installation,work,activationToken,"issuer","subject","health",Guid.NewGuid(),default);
                                Assert.Equal(scenario!="activation-http-health-invalid",await http.HealthAsync(connector,healthPermit,default));
                            }
                            if (scenario is "activation-connector" or "activation-connector-commit-unknown" or "activation-connector-real-unknown")
                            {
                                var activationOptions=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Pooling=false,Options="-c log_parameter_max_length=0 -c log_parameter_max_length_on_error=0" };
                                await using var proxy=scenario=="activation-connector-real-unknown" ? await PostgresCommitDropProxy.StartAsync(activationOptions.Host,activationOptions.Port) : null;
                                if (proxy is not null) { activationOptions.Host="127.0.0.1"; activationOptions.Port=proxy.Port; activationOptions.SslMode=SslMode.Disable; activationOptions.Pooling=true; }
                                var opened=0;
                                Func<IPAddress,int,CancellationToken,Task<Stream>> open=(ip,port,ct) =>
                                {
                                    Assert.Equal(address,ip); Assert.Equal(new Uri(origin).Port,port); Interlocked.Increment(ref opened);
                                    return Task.FromResult<Stream>(new MemoryStream());
                                };
                                Func<NpgsqlTransaction,CancellationToken,Task>? commit=scenario=="activation-connector-commit-unknown" ? async (tx,ct) => { await tx.CommitAsync(ct); throw new IOException("lost acknowledgement"); } : null;
                                await using var connector=new InstallationActivationCapabilityClient(activationOptions.ConnectionString,Dns.GetHostAddressesAsync,open,commit);
                                using var attempt=await connector.IssueAsync(tenant,installation,work,activationToken,"issuer","subject","challenge",Guid.NewGuid(),default);
                                proxy?.DropNextCommitAcknowledgement();
                                if (scenario=="activation-connector")
                                {
                                    await using var stream=await connector.ConnectAsync(attempt,default); Assert.Equal(1,opened);
                                }
                                else
                                {
                                    var error=await Assert.ThrowsAsync<InvalidOperationException>(() => connector.ConnectAsync(attempt,default));
                                    Assert.Equal("INSTALL_PERMIT_COMMIT_UNKNOWN",error.Message); Assert.Equal(0,opened);
                                    if (proxy is not null) Assert.True(proxy.DroppedCommit);
                                }
                                Assert.True(attempt.SecretDiscarded);
                                await Assert.ThrowsAsync<InvalidOperationException>(() => connector.ConnectAsync(attempt,default));
                            }
                            if (scenario.StartsWith("activation-permit",StringComparison.Ordinal))
                            {
                                await Exec(admin,"SET log_parameter_max_length=0; SET log_parameter_max_length_on_error=0");
                                var nonce=RandomNumberGenerator.GetBytes(32); var correlationId=Guid.NewGuid();
                                Guid permitId; string target;
                                await using (var issue=await admin.BeginTransactionAsync(IsolationLevel.ReadCommitted))
                                {
                                    var permit=await InstallationActivationPermitIssuer.IssueAsync(admin,issue,tenant,installation,work,activationToken,"issuer","subject","challenge",correlationId,SHA256.HashData(nonce),default);
                                    Assert.NotNull(permit); permitId=permit.Id; target=permit.Target.OriginalString;
                                    Assert.Equal(origin+"/.well-known/crm-installation-challenge",target);
                                    await issue.CommitAsync();
                                }
                                var targetHash=SHA256.HashData(Encoding.UTF8.GetBytes(target));
                                if (scenario!="activation-permit")
                                {
                                    if (scenario=="activation-permit-policy-changed")
                                        await Exec(owner,"SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { origin },new[] { address+"/32" },Guid.NewGuid(),1L);
                                    if (scenario=="activation-permit-trust-revoked")
                                        await Exec(owner,"SELECT platform.replace_installation_trust($1,$2,$3)",Encoding.UTF8.GetBytes(JsonSerializer.Serialize(trust).Replace("\"active\"","\"revoked\"",StringComparison.Ordinal)),Guid.NewGuid(),1L);
                                    if (scenario=="activation-permit-delivery-missing")
                                        await Exec(owner,"DELETE FROM platform.installation_credential_deliveries WHERE tenant_id=$1 AND operation_id=$2",tenant,operation);
                                    if (scenario=="activation-permit-expired")
                                        await Exec(owner,"UPDATE platform.installation_activation_permits SET issued_at=t.n-interval '10 seconds',expires_at=t.n-interval '5 seconds' FROM (SELECT clock_timestamp() AS n) t WHERE tenant_id=$1 AND id=$2",tenant,permitId);
                                    Assert.Null(await Exec(admin,"SELECT remaining_micros FROM platform.consume_installation_activation_permit($1,$2,$3,$4,$5,'issuer','subject','challenge',$6,$7,$8)",tenant,installation,permitId,work,activationToken,targetHash,correlationId,nonce));
                                    return;
                                }
                                var deniedPermit=await Assert.ThrowsAsync<PostgresException>(() => Exec(app,"SELECT remaining_micros FROM platform.consume_installation_activation_permit($1,$2,$3,$4,$5,'issuer','subject','challenge',$6,$7,$8)",tenant,installation,permitId,work,activationToken,targetHash,correlationId,nonce));
                                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,deniedPermit.SqlState);
                                Assert.Null(await Exec(admin,"SELECT remaining_micros FROM platform.consume_installation_activation_permit($1,$2,$3,$4,$5,'issuer','subject','challenge',$6,$7,$8)",other,installation,permitId,work,activationToken,targetHash,correlationId,nonce));
                                Assert.Null(await Exec(admin,"SELECT remaining_micros FROM platform.consume_installation_activation_permit($1,$2,$3,$4,$5,'issuer','subject','challenge',$6,$7,$8)",tenant,installation,permitId,work,activationToken+1,targetHash,correlationId,nonce));
                                Assert.Null(await Exec(admin,"SELECT remaining_micros FROM platform.consume_installation_activation_permit($1,$2,$3,$4,$5,'issuer','subject','challenge',$6,$7,$8)",tenant,installation,permitId,work,activationToken,targetHash,correlationId,RandomNumberGenerator.GetBytes(32)));
                                await using (var consume=await admin.BeginTransactionAsync(IsolationLevel.ReadCommitted))
                                {
                                    var left=await Exec(admin,"SELECT remaining_micros FROM platform.consume_installation_activation_permit($1,$2,$3,$4,$5,'issuer','subject','challenge',$6,$7,$8)",tenant,installation,permitId,work,activationToken,targetHash,correlationId,nonce);
                                    Assert.True((long)left!>0); await consume.CommitAsync();
                                }
                                Assert.Null(await Exec(admin,"SELECT remaining_micros FROM platform.consume_installation_activation_permit($1,$2,$3,$4,$5,'issuer','subject','challenge',$6,$7,$8)",tenant,installation,permitId,work,activationToken,targetHash,correlationId,nonce));
                                await using (var issue=await admin.BeginTransactionAsync(IsolationLevel.ReadCommitted))
                                {
                                    var health=await InstallationActivationPermitIssuer.IssueAsync(admin,issue,tenant,installation,work,activationToken,"issuer","subject","health",correlationId,SHA256.HashData(nonce),default);
                                    Assert.NotNull(health); Assert.Equal(origin+"/health",health.Target.OriginalString);
                                    await issue.CommitAsync();
                                    var healthHash=SHA256.HashData(Encoding.UTF8.GetBytes(health.Target.OriginalString));
                                    Assert.Null(await Exec(admin,"SELECT remaining_micros FROM platform.consume_installation_activation_permit($1,$2,$3,$4,$5,'issuer','subject','challenge',$6,$7,$8)",tenant,installation,health.Id,work,activationToken,healthHash,correlationId,nonce));
                                    Assert.True((long)(await Exec(admin,"SELECT remaining_micros FROM platform.consume_installation_activation_permit($1,$2,$3,$4,$5,'issuer','subject','health',$6,$7,$8)",tenant,installation,health.Id,work,activationToken,healthHash,correlationId,nonce))!>0);
                                }
                                await using (var issue=await admin.BeginTransactionAsync(IsolationLevel.ReadCommitted))
                                {
                                    var permit=await InstallationActivationPermitIssuer.IssueAsync(admin,issue,tenant,installation,work,activationToken,"issuer","subject","challenge",correlationId,SHA256.HashData(nonce),default);
                                    Assert.NotNull(permit); permitId=permit.Id; await issue.CommitAsync();
                                }
                                Assert.True(await InstallationCredentialRetirement.RetireAsync(owner,tenant,installation,operation,"issuer","subject",provider,default));
                                Assert.Null(await Exec(admin,"SELECT remaining_micros FROM platform.consume_installation_activation_permit($1,$2,$3,$4,$5,'issuer','subject','challenge',$6,$7,$8)",tenant,installation,permitId,work,activationToken,targetHash,correlationId,nonce));
                            }
                            if (scenario=="retire-audit-failure")
                            {
                                await Exec(owner,"CREATE FUNCTION audit.test_fail_vault_retirement() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.action='installation.vault_retired' THEN RAISE EXCEPTION 'injected'; END IF; RETURN NEW; END $$");
                                await Exec(owner,"CREATE TRIGGER test_fail_vault_retirement BEFORE INSERT ON audit.entries FOR EACH ROW EXECUTE FUNCTION audit.test_fail_vault_retirement()");
                                await Assert.ThrowsAsync<PostgresException>(() => InstallationCredentialRetirement.RetireAsync(owner,tenant,installation,operation,"issuer","subject",provider,default));
                                Assert.Equal("vault_retiring",await Exec(owner,"SELECT state FROM platform.installation_credential_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                                Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.vault_retirement_requested'",tenant,installation));
                                Assert.Equal(0L,await Exec(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.vault_retired'",tenant,installation));
                                await Assert.ThrowsAsync<VaultSecretException>(() => provider.ReadExactAsync(binding,1,default));
                                await Assert.ThrowsAsync<VaultSecretException>(() => InstallationCredentialRetirement.RetireAsync(owner,tenant,installation,operation,"issuer","subject",provider,default));
                            }
                            if (scenario=="retire-commit-unknown")
                            {
                                var settings=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString) { SslMode=SslMode.Disable,Pooling=false };
                                await using var proxy=await PostgresCommitDropProxy.StartAsync(settings.Host,settings.Port);
                                settings.Host="127.0.0.1"; settings.Port=proxy.Port;
                                await using var uncertain=new NpgsqlConnection(settings.ConnectionString); await uncertain.OpenAsync();
                                await Exec(uncertain,"SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
                                proxy.DropNextCommitAcknowledgement();
                                var error=await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationCredentialRetirement.RetireAsync(uncertain,tenant,installation,operation,"issuer","subject",provider,default));
                                Assert.Equal("INSTALL_COMMIT_UNKNOWN",error.Reason); Assert.True(proxy.DroppedCommit);
                                Assert.Equal("vault_retiring",await Exec(owner,"SELECT state FROM platform.installation_credential_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                                using (var remains=await provider.ReadExactAsync(binding,1,default)) Assert.Equal(32,remains.Bytes.Length);
                                Assert.True(await InstallationCredentialRetirement.RetireAsync(owner,tenant,installation,operation,"issuer","subject",provider,default));
                                Assert.Equal("vault_retired",await Exec(owner,"SELECT state FROM platform.installation_credential_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                            }
                            if (scenario=="retire-unavailable")
                            {
                                using var listener=new TcpListener(IPAddress.Loopback,0); listener.Start();
                                var port=((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
                                using var unavailable=new VaultKv2SecretStore(new Uri($"http://127.0.0.1:{port}/"),"fixture",vault.Token,allowInsecureLoopback:true);
                                await Assert.ThrowsAsync<VaultSecretException>(() => InstallationCredentialRetirement.RetireAsync(owner,tenant,installation,operation,"issuer","subject",unavailable,default));
                                Assert.Equal("vault_retiring",await Exec(owner,"SELECT state FROM platform.installation_credential_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                                var rollback=await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128600000_IntegrationReceiverTrust"));
                                Assert.Contains("vault retirement in progress",rollback.MessageText);
                                Assert.True(await InstallationCredentialRetirement.RetireAsync(owner,tenant,installation,operation,"issuer","subject",provider,default));
                                Assert.Equal("vault_retired",await Exec(owner,"SELECT state FROM platform.installation_credential_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                            }
                            if (scenario=="retire")
                            {
                                var deniedRetire=await Assert.ThrowsAsync<PostgresException>(() => Exec(app,"SELECT * FROM platform.begin_installation_vault_retirement($1,$2,$3,'issuer','subject')",tenant,installation,operation));
                                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,deniedRetire.SqlState);
                                await Exec(admin,"SET log_parameter_max_length=0; SET log_parameter_max_length_on_error=0");
                                var issued=await InstallationChallengeIssuer.IssueAsync(admin,tenant,installation,work,activationToken,"issuer","subject",generation,default);
                                Assert.NotNull(issued);
                                var source=$"/modules/{issued.ModuleId}/installations/{installation:D}";
                                var frame=$"crm-install-challenge-v1\nPOST\n/.well-known/crm-installation-challenge\n{issued.ChallengeId:D}\n{installation:D}\n{issued.ManifestHash}\n{source}\n{issued.Nonce}\n{issued.ExpiresAt}\n";
                                var challengeSignature=Base64Url.EncodeToString(HMACSHA256.HashData(recovered.Bytes.Span,Encoding.ASCII.GetBytes(frame)));
                                var answer=JsonSerializer.SerializeToUtf8Bytes(new { challengeId=issued.ChallengeId.ToString("D"),installationId=installation.ToString("D"),manifestHash=issued.ManifestHash,source,nonce=issued.Nonce,expiresAt=issued.ExpiresAt,signature=challengeSignature });
                                await using (var locked=await admin.BeginTransactionAsync())
                                {
                                    var trustRevision=(long)(await Exec(owner,"SELECT revision FROM platform.installation_trust_head WHERE singleton"))!;
                                    Assert.Equal(true,await Exec(admin,"SELECT platform.issue_installation_challenge($1,$2,$3,$4,'issuer','subject',$5,$6,$7,$8,$9)",tenant,installation,work,activationToken,prepared.ApprovalRevision,trustRevision,generation,Guid.NewGuid(),SHA256.HashData(RandomNumberGenerator.GetBytes(32))));
                                    var retiring=InstallationCredentialRetirement.RetireAsync(owner,tenant,installation,operation,"issuer","subject",provider,default);
                                    Assert.NotSame(retiring,await Task.WhenAny(retiring,Task.Delay(250)));
                                    await locked.CommitAsync();
                                    Assert.True(await retiring.WaitAsync(TimeSpan.FromSeconds(10)));
                                }
                                Assert.Null(await InstallationChallengeIssuer.IssueAsync(admin,tenant,installation,work,activationToken,"issuer","subject",generation,default));
                                await using (var consume=await owner.BeginTransactionAsync())
                                {
                                    Assert.False(await InstallationChallengeConsumer.VerifyAndConsumeAsync(owner,consume,tenant,installation,work,activationToken,"issuer","subject",generation,issued,answer,recovered.Bytes,default));
                                    await consume.RollbackAsync();
                                }
                                Assert.Equal("vault_retired",await Exec(owner,"SELECT state FROM platform.installation_credential_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                                Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.vault_retirement_requested'",tenant,installation));
                                Assert.Equal(1L,await Exec(owner,"SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.vault_retired'",tenant,installation));
                                await Assert.ThrowsAsync<VaultSecretException>(() => provider.ReadExactAsync(binding,1,default));
                                Assert.False(await InstallationCredentialRetirement.RetireAsync(owner,tenant,installation,operation,"issuer","subject",provider,default));
                                var blocked=await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261128500000_InstallationPendingUninstall"));
                                Assert.Contains("forward fix",blocked.MessageText);
                            }
                        }
                        else
                        {
                            await Assert.ThrowsAsync<VaultSecretException>(() => provider.ReadExactAsync(binding,1,default));
                            Assert.False(await InstallationCredentialIntentStore.BeginWriteAsync(owner,tenant,installation,work,activationToken,"issuer","subject",prepared,default));
                        }
                        return;
                    }
                    if (scenario=="begin-unknown")
                    {
                        var settings=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString) { SslMode=SslMode.Disable,Pooling=false };
                        await using var proxy=await PostgresCommitDropProxy.StartAsync(settings.Host,settings.Port);
                        settings.Host="127.0.0.1"; settings.Port=proxy.Port;
                        await using var uncertain=new NpgsqlConnection(settings.ConnectionString); await uncertain.OpenAsync();
                        proxy.DropNextCommitAcknowledgement();
                        var error=await Assert.ThrowsAsync<BootstrapProcessingException>(() => InstallationCredentialIntentStore.BeginWriteAsync(uncertain,tenant,installation,work,activationToken,"issuer","subject",prepared,default,providerPin:new string('a',64)));
                        Assert.Equal("INSTALL_COMMIT_UNKNOWN",error.Reason); Assert.True(proxy.DroppedCommit);
                    }
                    else
                    {
                        await using var first=new NpgsqlConnection(db.MigrationConnectionString);
                        await using var second=new NpgsqlConnection(db.MigrationConnectionString);
                        await first.OpenAsync(); await second.OpenAsync();
                        var begins=await Task.WhenAll(
                            InstallationCredentialIntentStore.BeginWriteAsync(first,tenant,installation,work,activationToken,"issuer","subject",prepared,default,providerPin:new string('a',64)),
                            InstallationCredentialIntentStore.BeginWriteAsync(second,tenant,installation,work,activationToken,"issuer","subject",prepared,default,providerPin:new string('a',64)));
                        Assert.Single(begins.Where(begin => begin));
                    }
                    Assert.False(await InstallationCredentialIntentStore.BeginWriteAsync(owner,tenant,installation,work,activationToken,"issuer","subject",prepared,default));
                    Assert.Equal("writing",await Exec(owner,"SELECT state FROM platform.installation_credential_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                    if (scenario=="begin-unknown") return;
                    Assert.Equal(false,await Exec(owner,"SELECT platform.finish_installation_credential_write($1,$2,$3,$4)",tenant,operation,activationToken+1,1L));
                    await Exec(owner,"UPDATE platform.memberships SET status='inactive' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                    Assert.Equal(false,await Exec(owner,"SELECT platform.finish_installation_credential_write($1,$2,$3,$4)",tenant,operation,activationToken,1L));
                    await Exec(owner,"UPDATE platform.memberships SET status='active' WHERE tenant_id=$1 AND issuer='issuer' AND subject='subject'",tenant);
                    Assert.Equal(true,await Exec(owner,"SELECT platform.finish_installation_credential_write($1,$2,$3,$4)",tenant,operation,activationToken,1L));
                    Assert.Equal("stored",await Exec(owner,"SELECT state FROM platform.installation_credential_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
                    Assert.Equal(false,await Exec(owner,"SELECT platform.finish_installation_credential_write($1,$2,$3,$4)",tenant,operation,activationToken,1L));
                    var denied=await Assert.ThrowsAsync<PostgresException>(() => Exec(app,"SELECT count(*) FROM platform.installation_credential_intents"));
                    Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
                }
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree:true); await process.WaitForExitAsync(); }
                Assert.DoesNotContain(workerPassword,await stdout); Assert.DoesNotContain(workerPassword,await stderr);
            }
        }
        finally { await server.StopAsync(); Directory.Delete(directory,true); }
    }

    [Fact]
    public async Task Migrator_process_provisions_the_dedicated_worker_role()
    {
        var password=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString).Password!;
        var result=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,
            arguments:["--installation-worker-role",workerRole]);
        Assert.Equal(0,result.ExitCode);
        Assert.DoesNotContain(password,result.StandardOutput+result.StandardError);
        var workerConnection=new NpgsqlConnectionStringBuilder(db.AdminConnectionString)
            { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        await using var worker=new NpgsqlConnection(workerConnection);
        await worker.OpenAsync();
        await DatabaseRoleGrants.ValidateInstallationRuntimePrivilegesSelfAsync(worker,workerRole,db.ApplicationRole,default);
        var wrongOwner=await MigratorProcess.RunAsync(db.AdminConnectionString,db.ApplicationRole,
            arguments:["--installation-worker-role",workerRole]);
        Assert.NotEqual(0,wrongOwner.ExitCode);
        var appRole=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,
            arguments:["--installation-worker-role",db.ApplicationRole]);
        Assert.NotEqual(0,appRole.ExitCode);
        using var process=StartWorkerProcess(workerConnection,db.ApplicationRole);
        var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            object? state=null;
            while (!process.HasExited && !timeout.IsCancellationRequested)
            {
                state=await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work);
                if (Equals(state,"leased")) break;
                await Task.Delay(50,timeout.Token);
            }
            Assert.Equal("leased",state);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree:true); await process.WaitForExitAsync(); }
            Assert.DoesNotContain(workerPassword,await stdout); Assert.DoesNotContain(workerPassword,await stderr);
        }
    }

    [Fact]
    public async Task Operator_process_publishes_policy_using_the_migration_owner()
    {
        var path=Path.Combine(Path.GetTempPath(),"crm-policy-"+Guid.NewGuid().ToString("N")+".json");
        var password=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString).Password!;
        try
        {
            await File.WriteAllTextAsync(path,"""
                {"trust":{"publishers":[],"namespaces":[]},"allowedOrigins":["https://module.example"],"privateNetworks":[],"expectedTrustRevision":0,"expectedEgressRevision":0}
                """);
            var result=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,
                arguments:["--installation-policy",path]);
            Assert.Equal(0,result.ExitCode);
            Assert.DoesNotContain(password,result.StandardOutput+result.StandardError);
            Assert.Equal(1L,await Exec(owner,"SELECT revision FROM platform.installation_trust_head"));
            Assert.Equal(1L,await Exec(owner,"SELECT revision FROM platform.installation_egress_policy_head"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Operator_process_rejects_invalid_policy_and_untrusted_role_without_writes()
    {
        var path=Path.Combine(Path.GetTempPath(),"crm-policy-"+Guid.NewGuid().ToString("N")+".json");
        var marker=Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(path,"{\"secret_marker\":\""+marker+"\"}");
            var malformed=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--installation-policy",path]);
            Assert.NotEqual(0,malformed.ExitCode); Assert.DoesNotContain(marker,malformed.StandardOutput+malformed.StandardError);
            using (var error=JsonDocument.Parse(malformed.StandardError.Trim()))
            {
                Assert.Equal("INSTALL_OPERATOR_UNAVAILABLE",error.RootElement.GetProperty("reasonToken").GetString());
                Assert.True(Guid.TryParse(error.RootElement.GetProperty("correlationId").GetString(),out var id)); Assert.NotEqual(Guid.Empty,id);
            }
            await File.WriteAllTextAsync(path,"""
                {"trust":{"publishers":[],"namespaces":[]},"allowedOrigins":["https://module.example"],"privateNetworks":[],"expectedTrustRevision":0,"expectedEgressRevision":0}
                """);
            var unauthorized=await MigratorProcess.RunAsync(db.AdminConnectionString,db.ApplicationRole,arguments:["--installation-policy",path]);
            Assert.NotEqual(0,unauthorized.ExitCode);
            Assert.Equal(0L,await Exec(owner,"SELECT revision FROM platform.installation_trust_head"));
            Assert.Equal(0L,await Exec(owner,"SELECT revision FROM platform.installation_egress_policy_head"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Operator_bootstrap_validates_and_atomically_publishes_trust_and_egress()
    {
        var snapshot="{\"publishers\":[],\"namespaces\":[]}"u8.ToArray();
        await using (var untrusted=await admin.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var error=await Assert.ThrowsAsync<InvalidOperationException>(() => InstallationOperatorBootstrap.ApplyAsync(admin,untrusted,
                snapshot,["https://module.example"],[],0,0,Guid.NewGuid(),default));
            Assert.Equal("INSTALL_OPERATOR_ROLE_UNSAFE",error.Message);
            await untrusted.RollbackAsync();
        }
        await using (var invalid=await owner.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => InstallationOperatorBootstrap.ApplyAsync(owner,invalid,
                snapshot,["http://unsafe.example"],[],0,0,Guid.NewGuid(),default));
            await invalid.RollbackAsync();
        }
        Assert.Equal(0L,await Exec(owner,"SELECT revision FROM platform.installation_trust_head"));
        await using (var transaction=await owner.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var revisions=await InstallationOperatorBootstrap.ApplyAsync(owner,transaction,snapshot,["https://module.example"],[],0,0,Guid.NewGuid(),default);
            Assert.Equal((1L,1L),revisions);
            await transaction.RollbackAsync();
        }
        Assert.Equal(0L,await Exec(owner,"SELECT revision FROM platform.installation_trust_head"));
        Assert.Equal(0L,await Exec(owner,"SELECT revision FROM platform.installation_egress_policy_head"));
        await using (var transaction=await owner.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var revisions=await InstallationOperatorBootstrap.ApplyAsync(owner,transaction,snapshot,["https://module.example"],[],0,0,Guid.NewGuid(),default);
            Assert.Equal((1L,1L),revisions);
            await transaction.CommitAsync();
        }
        Assert.Equal(1L,await Exec(owner,"SELECT revision FROM platform.installation_trust_head"));
        Assert.Equal(1L,await Exec(owner,"SELECT revision FROM platform.installation_egress_policy_head"));
        await using (var stale=await owner.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            await Assert.ThrowsAsync<PostgresException>(() => InstallationOperatorBootstrap.ApplyAsync(owner,stale,
                snapshot,["https://module.example"],[],1,0,Guid.NewGuid(),default));
            await stale.RollbackAsync();
        }
        Assert.Equal(1L,await Exec(owner,"SELECT revision FROM platform.installation_trust_head"));
        Assert.Equal(1L,await Exec(owner,"SELECT revision FROM platform.installation_egress_policy_head"));
    }

    [Fact]
    public async Task Runtime_provisioning_requires_the_schema_owner_session()
    {
        await DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default);
        var error=await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DatabaseRoleGrants.ApplyInstallationRuntimeAsync(admin,workerRole,db.ApplicationRole,default));
        Assert.Equal("INSTALL_WORKER_ROLE_UNSAFE",error.Message);
    }

    [Fact]
    public async Task Runtime_role_provisioning_is_exact_idempotent_and_separate_from_application()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        await DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default);
        await DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default);
        await using var worker = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString);
        await worker.OpenAsync();
        await DatabaseRoleGrants.ValidateInstallationRuntimePrivilegesSelfAsync(worker,workerRole,db.ApplicationRole,default);
        var denied=await Assert.ThrowsAsync<PostgresException>(() => Exec(worker,"SELECT * FROM platform.installation_work"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,denied.SqlState);
        Assert.Equal(false,await Exec(owner,"SELECT has_function_privilege($1,'platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text)','EXECUTE')",db.ApplicationRole));
        await DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true);
    }

    [Fact]
    public async Task Runtime_role_provisioning_fails_atomically_on_excess_privilege()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        await Exec(owner,$"GRANT SELECT ON platform.installation_work TO {PostgresFixture.Quote(workerRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default));
        Assert.Equal(false,await Exec(owner,"SELECT has_function_privilege($1,'platform.get_installation_work_source(uuid,uuid,bigint)','EXECUTE')",workerRole));
    }

    [Fact]
    public async Task Issuer_preparation_role_is_separate_and_has_only_scoped_functions()
    {
        var configured=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--installation-issuer-role",workerRole]);
        Assert.Equal(0,configured.ExitCode);
        var unsafeRole=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--installation-issuer-role",db.ApplicationRole]);
        Assert.NotEqual(0,unsafeRole.ExitCode);
        await using var worker=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString);
        await worker.OpenAsync();
        await DatabaseRoleGrants.ValidateInstallationIssuerRuntimeSelfAsync(worker,workerRole,db.ApplicationRole,default);
        Assert.Equal(true,await Exec(worker,"SELECT has_function_privilege(current_user,'platform.advance_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,uuid,text,text,text)','EXECUTE')"));
        Assert.Equal(false,await Exec(worker,"SELECT has_table_privilege(current_user,'platform.installation_issuer_provision_intents','SELECT')"));
        Assert.Equal(false,await Exec(worker,"SELECT has_function_privilege(current_user,'platform.lock_installation_trust()','EXECUTE')"));
        Assert.Equal(false,await Exec(worker,"SELECT has_function_privilege(current_user,'platform.finish_installation_disable(uuid,uuid,bigint)','EXECUTE')"));
        Assert.Equal(false,await Exec(owner,"SELECT has_function_privilege($1,'platform.advance_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,uuid,text,text,text)','EXECUTE')",db.ApplicationRole));
    }

    [Fact]
    public async Task Issuer_preparation_rejects_unprovisioned_role_before_external_calls()
    {
        await using var worker=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString);
        await worker.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => InstallationActivationPreparation.RunAuthorizedAsync(worker,workerRole,db.ApplicationRole,tenant,Guid.NewGuid(),work,1,"issuer","subject",
            "https://issuer.example","fixture","gate",Guid.NewGuid(),null!,null!,"",default));
    }

    [Theory]
    [InlineData("table")]
    [InlineData("function")]
    [InlineData("public")]
    [InlineData("rls")]
    [InlineData("missing")]
    public async Task Application_readiness_refuses_issuer_intent_privilege_drift(string scenario)
    {
        await DatabaseRoleGrants.ApplyAsync(owner,db.ApplicationRole,default);
        var target=scenario=="public" ? "PUBLIC" : PostgresFixture.Quote(db.ApplicationRole);
        if (scenario=="missing") await Exec(owner,"DROP TABLE platform.installation_issuer_provision_intents");
        else if (scenario=="rls") await Exec(owner,"ALTER TABLE platform.installation_issuer_provision_intents NO FORCE ROW LEVEL SECURITY");
        else if (scenario=="table") await Exec(owner,$"GRANT SELECT ON platform.installation_issuer_provision_intents TO {target}");
        else await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.advance_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,uuid,text,text,text) TO {target}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }

    [Fact]
    public async Task Runtime_role_provisioning_refuses_public_execution_without_partial_grants()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        await Exec(owner,"GRANT EXECUTE ON FUNCTION platform.lock_installation_trust() TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default));
        Assert.Equal(false,await Exec(owner,"SELECT has_function_privilege($1,'platform.get_installation_work_source(uuid,uuid,bigint)','EXECUTE')",workerRole));
    }

    [Fact]
    public async Task Runtime_role_provisioning_refuses_sensitive_application_privilege_without_partial_grants()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text) TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default));
        Assert.Equal(false,await Exec(owner,"SELECT has_function_privilege($1,'platform.get_installation_work_source(uuid,uuid,bigint)','EXECUTE')",workerRole));
    }

    [Fact]
    public async Task Runtime_role_provisioning_refuses_delegable_function_privilege_without_partial_grants()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.lock_installation_trust() TO {PostgresFixture.Quote(workerRole)} WITH GRANT OPTION");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default));
        Assert.Equal(false,await Exec(owner,"SELECT has_function_privilege($1,'platform.get_installation_work_source(uuid,uuid,bigint)','EXECUTE')",workerRole));
    }

    [Fact]
    public async Task Runtime_role_provisioning_refuses_delegable_schema_privilege_without_partial_grants()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        await Exec(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(workerRole)} WITH GRANT OPTION");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default));
        Assert.Equal(false,await Exec(owner,"SELECT has_function_privilege($1,'platform.get_installation_work_source(uuid,uuid,bigint)','EXECUTE')",workerRole));
    }

    [Fact]
    public async Task Runtime_role_provisioning_refuses_untrusted_function_owner_without_partial_grants()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        var other="other_"+Guid.NewGuid().ToString("N");
        await Exec(admin,$"CREATE ROLE {PostgresFixture.Quote(other)} LOGIN NOSUPERUSER NOBYPASSRLS");
        await Exec(admin,$"ALTER FUNCTION platform.lock_installation_trust() OWNER TO {PostgresFixture.Quote(other)}");
        var migratorRole=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString).Username;
        await Exec(admin,$"GRANT EXECUTE ON FUNCTION platform.lock_installation_trust() TO {PostgresFixture.Quote(migratorRole)} WITH GRANT OPTION");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default));
        Assert.Equal(false,await Exec(owner,"SELECT has_function_privilege($1,'platform.get_installation_work_source(uuid,uuid,bigint)','EXECUTE')",workerRole));
    }

    [Fact]
    public async Task Runtime_role_provisioning_refuses_other_principal_with_sensitive_access()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        var other="other_"+Guid.NewGuid().ToString("N");
        await Exec(admin,$"CREATE ROLE {PostgresFixture.Quote(other)} LOGIN NOSUPERUSER NOBYPASSRLS");
        await Exec(owner,$"GRANT EXECUTE ON FUNCTION platform.lock_installation_trust() TO {PostgresFixture.Quote(other)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default));
        Assert.Equal(false,await Exec(owner,"SELECT has_function_privilege($1,'platform.get_installation_work_source(uuid,uuid,bigint)','EXECUTE')",workerRole));
    }

    [Fact]
    public async Task Runtime_role_provisioning_refuses_untrusted_membership_in_function_owner()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        var other="other_"+Guid.NewGuid().ToString("N");
        var migratorRole=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString).Username;
        await Exec(admin,$"CREATE ROLE {PostgresFixture.Quote(other)} LOGIN NOSUPERUSER NOBYPASSRLS");
        await Exec(admin,$"GRANT {PostgresFixture.Quote(migratorRole)} TO {PostgresFixture.Quote(other)} WITH INHERIT FALSE, SET TRUE");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default));
        Assert.Equal(false,await Exec(owner,"SELECT has_function_privilege($1,'platform.get_installation_work_source(uuid,uuid,bigint)','EXECUTE')",workerRole));
    }

    [Fact]
    public async Task Runtime_role_provisioning_rolls_back_grants_when_postcheck_fails()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        async Task AddUnexpectedGrant(NpgsqlConnection connection,NpgsqlTransaction transaction,CancellationToken ct)
        {
            await using var command=new NpgsqlCommand("GRANT EXECUTE ON FUNCTION platform.lock_installation_trust() TO PUBLIC",connection,transaction);
            await command.ExecuteNonQueryAsync(ct);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,AddUnexpectedGrant,default));
        Assert.Equal(false,await Exec(owner,"SELECT has_function_privilege($1,'platform.get_installation_work_source(uuid,uuid,bigint)','EXECUTE')",workerRole));
        Assert.Equal(false,await Exec(owner,"SELECT has_function_privilege('public','platform.lock_installation_trust()','EXECUTE')"));
    }

    [Fact]
    public async Task Runtime_role_provisioning_detects_concurrent_privilege_change_before_postcheck()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        async Task ConcurrentGrant(NpgsqlConnection _,NpgsqlTransaction __,CancellationToken ct)
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(3));
            var options=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString) { Pooling=false };
            await using var other=new NpgsqlConnection(options.ConnectionString); await other.OpenAsync(deadline.Token);
            await using var command=new NpgsqlCommand($"GRANT SELECT ON platform.installation_work TO {PostgresFixture.Quote(workerRole)}",other);
            await command.ExecuteNonQueryAsync(deadline.Token);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,ConcurrentGrant,default));
        Assert.Equal(false,await Exec(owner,"SELECT has_function_privilege($1,'platform.get_installation_work_source(uuid,uuid,bigint)','EXECUTE')",workerRole));
        Assert.Equal(true,await Exec(owner,"SELECT has_table_privilege($1,'platform.installation_work','SELECT')",workerRole));
    }

    [Fact]
    public async Task Runtime_role_provisioning_reports_actual_lost_commit_and_revalidates_retry()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner,workerRole,db.ApplicationRole,default);
        var options=new NpgsqlConnectionStringBuilder(db.MigrationConnectionString) { SslMode=SslMode.Disable,Pooling=false };
        await using var proxy=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port);
        options.Host="127.0.0.1"; options.Port=proxy.Port;
        await using var uncertain=new NpgsqlConnection(options.ConnectionString); await uncertain.OpenAsync();
        proxy.DropNextCommitAcknowledgement();
        var error=await Assert.ThrowsAsync<BootstrapProcessingException>(() => DatabaseRoleGrants.ApplyInstallationRuntimeAsync(uncertain,workerRole,db.ApplicationRole,default));
        Assert.Equal("INSTALL_COMMIT_UNKNOWN",error.Reason); Assert.NotEqual(Guid.Empty,error.CorrelationId); Assert.True(proxy.DroppedCommit);
        var log=new WorkerLog(); BootstrapFailureLogging.Write(log,error);
        var message=Assert.Single(log.Messages); Assert.Contains(error.Reason,message); Assert.Contains(error.CorrelationId.ToString(),message);
        Assert.DoesNotContain(options.Password,message); Assert.DoesNotContain(options.ConnectionString,message);
        Assert.Equal(true,await Exec(owner,"SELECT has_function_privilege($1,'platform.get_installation_work_source(uuid,uuid,bigint)','EXECUTE')",workerRole));
        await DatabaseRoleGrants.ApplyInstallationRuntimeAsync(owner,workerRole,db.ApplicationRole,default);
        await using var worker=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString);
        await worker.OpenAsync(); await DatabaseRoleGrants.ValidateInstallationRuntimePrivilegesSelfAsync(worker,workerRole,db.ApplicationRole,default);
    }

    [Fact]
    public async Task Runtime_scans_work_with_one_verified_database_identity()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        await GrantRuntimeFunctionsAsync();
        var options = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=true,MinPoolSize=0,MaxPoolSize=3 };
        var log = new WorkerLog();
        await using var runtime = new InstallationWorkerRuntime(options.ConnectionString,db.ApplicationRole,log);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = runtime.RunAsync(TimeSpan.FromSeconds(1),cancel.Token);
        object? state = null;
        try
        {
            while (!running.IsCompleted && !cancel.IsCancellationRequested)
            {
                state=await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work);
                if (Equals(state,"leased") && log.Messages.Any(message => message.Contains("INSTALL_GUARD_REJECTED",StringComparison.Ordinal))) break;
                await Task.Delay(25,cancel.Token);
            }
            Assert.Equal("leased",state); Assert.Contains(log.Messages,message => message.Contains("INSTALL_GUARD_REJECTED",StringComparison.Ordinal));
            Assert.DoesNotContain(log.Messages,message => message.Contains("INSTALL_LEASE_UNAVAILABLE",StringComparison.Ordinal));
            Assert.False(running.IsCompleted);
        }
        finally { cancel.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.False(runtime.HasPassedLatestPrivilegeCheck);
    }

    [Fact]
    public async Task Runtime_database_connection_failure_is_safe_and_correlated()
    {
        await Exec(admin, $"REVOKE CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} FROM PUBLIC, {PostgresFixture.Quote(workerRole)}");
        var options = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false };
        await using var runtime = new InstallationWorkerRuntime(options.ConnectionString,db.ApplicationRole,Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => runtime.RunAsync(TimeSpan.FromSeconds(1),default));
        Assert.Equal("INSTALL_WORKER_UNAVAILABLE",error.Reason); Assert.NotEqual(Guid.Empty,error.CorrelationId);
        var log = new WorkerLog(); BootstrapFailureLogging.Write(log,error);
        var message = Assert.Single(log.Messages); Assert.Contains(error.Reason,message); Assert.Contains(error.CorrelationId.ToString(),message);
        Assert.DoesNotContain(workerPassword,message); Assert.DoesNotContain(options.ConnectionString,message);
        Assert.False(runtime.HasPassedLatestPrivilegeCheck);
    }

    [Fact]
    public async Task Runtime_refuses_to_claim_work_before_full_privilege_check()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        var options = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false };
        await using var runtime = new InstallationWorkerRuntime(options.ConnectionString,db.ApplicationRole,Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var error = await Assert.ThrowsAsync<BootstrapProcessingException>(() => runtime.RunAsync(TimeSpan.FromSeconds(1),default));
        Assert.Equal("INSTALL_WORKER_ROLE_UNSAFE",error.Reason); Assert.NotEqual(Guid.Empty,error.CorrelationId);
        var log = new WorkerLog(); BootstrapFailureLogging.Write(log,error);
        var message = Assert.Single(log.Messages); Assert.Contains(error.Reason,message); Assert.Contains(error.CorrelationId.ToString(),message);
        Assert.DoesNotContain(workerPassword,message); Assert.DoesNotContain(options.ConnectionString,message);
        Assert.Equal("pending",await Exec(owner,"SELECT state FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work));
    }

    [Fact]
    public async Task Runtime_self_readiness_accepts_only_the_exact_worker_authority_functions()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        await GrantRuntimeFunctionsAsync();
        var connectionString = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString;
        await using var worker = new NpgsqlConnection(connectionString);
        await worker.OpenAsync();
        await DatabaseRoleGrants.ValidateInstallationRuntimePrivilegesSelfAsync(worker, workerRole, db.ApplicationRole, default);
        await Exec(owner, "DELETE FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work);
        await using (var runtime = new InstallationWorkerRuntime(connectionString,db.ApplicationRole,Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance))
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var running = runtime.RunAsync(TimeSpan.FromSeconds(1),cancel.Token);
            while (!runtime.HasPassedLatestPrivilegeCheck && !running.IsCompleted) await Task.Delay(25,cancel.Token);
            Assert.True(runtime.HasPassedLatestPrivilegeCheck);
            await Exec(owner, $"GRANT SELECT ON platform.installation_work TO {PostgresFixture.Quote(workerRole)}");
            var stopped = await Assert.ThrowsAsync<BootstrapProcessingException>(() => running);
            Assert.Equal("INSTALL_WORKER_ROLE_UNSAFE",stopped.Reason); Assert.False(runtime.HasPassedLatestPrivilegeCheck);
            await Exec(owner, $"REVOKE SELECT ON platform.installation_work FROM {PostgresFixture.Quote(workerRole)}");
        }
        await using (var runtime = new InstallationWorkerRuntime(connectionString,db.ApplicationRole,Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance))
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var running = runtime.RunAsync(TimeSpan.FromSeconds(1),cancel.Token);
            while (!runtime.HasPassedLatestPrivilegeCheck && !running.IsCompleted) await Task.Delay(25,cancel.Token);
            Assert.True(runtime.HasPassedLatestPrivilegeCheck); cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
            Assert.False(runtime.HasPassedLatestPrivilegeCheck);
            var again = await Assert.ThrowsAsync<BootstrapProcessingException>(() => runtime.RunAsync(TimeSpan.FromSeconds(1),default));
            Assert.Equal("INSTALL_WORKER_ALREADY_STARTED",again.Reason); Assert.NotEqual(Guid.Empty,again.CorrelationId);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerSelfAsync(worker, workerRole, db.ApplicationRole, default));
        await Exec(owner, $"REVOKE EXECUTE ON FUNCTION platform.get_installation_work_source(uuid,uuid,bigint) FROM {PostgresFixture.Quote(workerRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationRuntimePrivilegesSelfAsync(worker, workerRole, db.ApplicationRole, default));
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.get_installation_work_source(uuid,uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, $"GRANT SELECT ON platform.installation_work TO {PostgresFixture.Quote(workerRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationRuntimePrivilegesSelfAsync(worker, workerRole, db.ApplicationRole, default));
        await Exec(owner, $"REVOKE SELECT ON platform.installation_work FROM {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.store_installation_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[]) TO {PostgresFixture.Quote(workerRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationRuntimePrivilegesSelfAsync(worker, workerRole, db.ApplicationRole, default));
        await Exec(owner, $"REVOKE EXECUTE ON FUNCTION platform.store_installation_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[]) FROM {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "GRANT EXECUTE ON FUNCTION platform.get_installation_work_source(uuid,uuid,bigint) TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationRuntimePrivilegesSelfAsync(worker, workerRole, db.ApplicationRole, default));
        await Exec(owner, "REVOKE EXECUTE ON FUNCTION platform.get_installation_work_source(uuid,uuid,bigint) FROM PUBLIC");
        await Exec(owner, "CREATE SCHEMA runtime_probe; CREATE FUNCTION runtime_probe.extra() RETURNS integer LANGUAGE sql AS 'SELECT 1'");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationRuntimePrivilegesSelfAsync(worker, workerRole, db.ApplicationRole, default));
        await Exec(owner, "REVOKE EXECUTE ON FUNCTION runtime_probe.extra() FROM PUBLIC; CREATE TABLE runtime_probe.extra_table(id integer)");
        await DatabaseRoleGrants.ValidateInstallationRuntimePrivilegesSelfAsync(worker, workerRole, db.ApplicationRole, default);
        await Exec(owner, $"GRANT CREATE ON SCHEMA runtime_probe TO {PostgresFixture.Quote(workerRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationRuntimePrivilegesSelfAsync(worker, workerRole, db.ApplicationRole, default));
        await Exec(owner, $"REVOKE CREATE ON SCHEMA runtime_probe FROM {PostgresFixture.Quote(workerRole)}; GRANT SELECT ON runtime_probe.extra_table TO {PostgresFixture.Quote(workerRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationRuntimePrivilegesSelfAsync(worker, workerRole, db.ApplicationRole, default));
    }

    private async Task GrantRuntimeFunctionsAsync()
    {
        await Exec(owner, $"""
            GRANT EXECUTE ON FUNCTION platform.lock_installation_trust(), platform.lock_installation_actor(uuid,uuid),
            platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text),
            platform.bootstrap_sensitive_logging_safe(), platform.issue_installation_bootstrap_capability(uuid,uuid,bigint,text,text,uuid,bytea),
            platform.consume_installation_bootstrap_capability(uuid,uuid,uuid,bigint,text,text,uuid,bytea), platform.get_installation_work_source(uuid,uuid,bigint),
            platform.get_installation_schema_candidate(uuid,uuid,bigint), platform.claim_installation_schema_work(uuid),
            platform.heartbeat_installation_schema_work(uuid,uuid,bigint), platform.fail_installation_schema_work(uuid,uuid,bigint,text),
            platform.expire_installation_schema_work(uuid), platform.issue_installation_schema_permit(uuid,uuid,bigint,text,bytea,text,bigint,uuid,bytea),
            platform.consume_installation_schema_permit(uuid,uuid,uuid,bigint,bytea,uuid,bytea), platform.store_installation_schemas(uuid,uuid,bigint,text,bigint,text[],text[],text[],bytea[]),
            platform.get_installation_schema_correlation(uuid,uuid,bigint),
            platform.peek_installation_consent_request(uuid),platform.finish_installation_consent_request(uuid,uuid,text),
            platform.lock_installation_consent_actors(uuid,uuid,text,text),platform.lock_installation_consent_proof(uuid,uuid),
            platform.store_reverified_installation_consent(uuid,uuid,text,text,bigint,text,text[],uuid,bigint),
            platform.peek_installation_approval_request(uuid),platform.finish_installation_approval_request(uuid,uuid,text),
            platform.lock_installation_approval_proof(uuid,uuid,text,text),platform.store_installation_approval(uuid,uuid,text,text,bigint,text,text[],text[],text[],uuid,bigint) TO {PostgresFixture.Quote(workerRole)}
            """);
    }

    [Fact]
    public async Task Worker_self_readiness_requires_its_own_login_and_rejects_privilege_drift()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        await using var worker = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false }.ConnectionString);
        await worker.OpenAsync();
        await DatabaseRoleGrants.ValidateInstallationWorkerSelfAsync(worker, workerRole, db.ApplicationRole, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerSelfAsync(worker, db.ApplicationRole, db.ApplicationRole, default));
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerSelfAsync(admin, workerRole, db.ApplicationRole, default));
        await Exec(admin, "RESET ROLE");
        await Exec(owner, $"GRANT SELECT ON platform.installation_work TO {PostgresFixture.Quote(workerRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerSelfAsync(worker, workerRole, db.ApplicationRole, default));
    }

    [Fact]
    public async Task Worker_provisioning_grants_only_lease_functions_and_readiness_rejects_drift()
    {
        await DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        await DatabaseRoleGrants.ValidateInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default);
        await using var worker = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole, Password=workerPassword }.ConnectionString);
        await worker.OpenAsync();
        Assert.Equal(true, await Exec(worker, "SELECT has_function_privilege(current_user,'platform.list_installation_work_tenants(uuid,integer)','EXECUTE')"));
        Assert.Equal(true, await Exec(worker, "SELECT has_function_privilege(current_user,'platform.fail_installation_work(uuid,uuid,bigint,text)','EXECUTE') AND has_function_privilege(current_user,'platform.expire_installation_work(uuid)','EXECUTE')"));
        Assert.NotNull(await Exec(worker, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant));
        var denied = await Assert.ThrowsAsync<PostgresException>(() => Exec(worker, "SELECT * FROM platform.installation_work"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        await Exec(owner, $"REVOKE EXECUTE ON FUNCTION platform.heartbeat_installation_work(uuid,uuid,bigint) FROM {PostgresFixture.Quote(workerRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default));
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.heartbeat_installation_work(uuid,uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, $"GRANT SELECT ON platform.installation_work TO {PostgresFixture.Quote(workerRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default));
        await Exec(owner, $"REVOKE SELECT ON platform.installation_work FROM {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, $"GRANT SELECT(id) ON platform.installation_work TO {PostgresFixture.Quote(workerRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default));
        await Exec(owner, $"REVOKE SELECT(id) ON platform.installation_work FROM {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "ALTER FUNCTION platform.claim_installation_work(uuid) SET search_path=public");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default));
        await Exec(owner, "ALTER FUNCTION platform.claim_installation_work(uuid) SET search_path=pg_catalog");
        await Exec(admin, $"ALTER FUNCTION platform.claim_installation_work(uuid) OWNER TO {PostgresFixture.Quote(workerRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default));
    }

    [Fact]
    public async Task Worker_provisioning_rejects_application_role_and_role_membership()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, db.ApplicationRole, db.ApplicationRole, default));
        await Exec(admin, $"GRANT {PostgresFixture.Quote(workerRole)} TO {PostgresFixture.Quote(db.ApplicationRole)} WITH INHERIT FALSE, SET TRUE");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ApplyInstallationWorkerAsync(owner, workerRole, db.ApplicationRole, default));
    }

    [Fact]
    public async Task Claim_and_heartbeat_reject_stale_snapshot_isolation()
    {
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid), platform.heartbeat_installation_work(uuid,uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        foreach (var level in new[] { "repeatable read", "serializable" })
        {
            await Exec(admin, $"SET default_transaction_isolation='{level}'");
            var claim = await Assert.ThrowsAsync<PostgresException>(() => Exec(admin, "SELECT * FROM platform.claim_installation_work($1)", tenant));
            Assert.Contains("read committed", claim.MessageText);
            var heartbeat = await Assert.ThrowsAsync<PostgresException>(() => Exec(admin, "SELECT platform.heartbeat_installation_work($1,$2,$3)", tenant, work, 1L));
            Assert.Contains("read committed", heartbeat.MessageText);
        }
    }

    [Fact]
    public async Task Claim_skips_installation_locked_by_uninstall()
    {
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid) TO {PostgresFixture.Quote(workerRole)}");
        await using var uninstall = await owner.BeginTransactionAsync();
        await Exec(owner, "UPDATE platform.installations SET phase='uninstalled' WHERE tenant_id=$1", tenant);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        Assert.Null(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant).WaitAsync(TimeSpan.FromSeconds(4)));
        await uninstall.CommitAsync();
        Assert.Null(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant));
    }

    [Fact]
    public async Task Heartbeat_waits_for_uninstall_then_observes_committed_phase()
    {
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid), platform.heartbeat_installation_work(uuid,uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        var token = (long)(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant))!;
        await using var uninstall = await owner.BeginTransactionAsync();
        await Exec(owner, "UPDATE platform.installations SET phase='uninstalled' WHERE tenant_id=$1", tenant);
        var heartbeat = Exec(admin, "SELECT platform.heartbeat_installation_work($1,$2,$3)", tenant, work, token);
        Assert.NotSame(heartbeat, await Task.WhenAny(heartbeat, Task.Delay(250)));
        await uninstall.CommitAsync();
        Assert.Equal(false, await heartbeat.WaitAsync(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public async Task Claim_rejects_uninstalled_or_exhausted_work_and_app_cannot_claim()
    {
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        var forbidden = await Assert.ThrowsAsync<PostgresException>(() => Exec(app, "SELECT * FROM platform.claim_installation_work($1)", tenant));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, forbidden.SqlState);
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid) TO {PostgresFixture.Quote(workerRole)}");
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        await Exec(owner, "UPDATE platform.installations SET phase='uninstalled' WHERE tenant_id=$1", tenant);
        Assert.Null(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant));
        await Exec(owner, "UPDATE platform.installations SET phase='pending_manifest', created_at=clock_timestamp()-interval '25 hours' WHERE tenant_id=$1", tenant);
        Assert.Null(await Exec(admin, "SELECT claim_token FROM platform.claim_installation_work($1)", tenant));
    }

    [Fact]
    public async Task Readiness_rejects_app_role_claim_grant()
    {
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid) TO {PostgresFixture.Quote(db.ApplicationRole)}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
    }

    [Fact]
    public async Task Claims_are_exclusive_tenant_scoped_and_expired_claims_are_fenced()
    {
        await Exec(owner, $"GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid), platform.heartbeat_installation_work(uuid,uuid,bigint) TO {PostgresFixture.Quote(workerRole)}");
        async Task<long?> Claim(Guid selected)
        {
            await using var connection = new NpgsqlConnection(db.AdminConnectionString); await connection.OpenAsync();
            await Exec(connection, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
            var value = await Exec(connection, "SELECT claim_token FROM platform.claim_installation_work($1)", selected);
            return value is null or DBNull ? null : (long)value;
        }
        Assert.Null(await Claim(other));
        var results = await Task.WhenAll(Claim(tenant), Claim(tenant));
        var first = Assert.Single(results.Where(v => v.HasValue))!.Value;
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        Assert.Equal(true, await Exec(admin, "SELECT platform.heartbeat_installation_work($1,$2,$3)", tenant, work, first));
        var denied = await Assert.ThrowsAsync<PostgresException>(() => Exec(admin, "SELECT count(*) FROM platform.installation_work"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        await Exec(admin, "RESET ROLE");
        await Exec(owner, "UPDATE platform.installation_work SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND id=$2", tenant, work);
        var second = await Claim(tenant);
        Assert.True(second > first);
        await Exec(admin, $"SET ROLE {PostgresFixture.Quote(workerRole)}");
        Assert.Equal(false, await Exec(admin, "SELECT platform.heartbeat_installation_work($1,$2,$3)", tenant, work, first));
        Assert.Equal(true, await Exec(admin, "SELECT platform.heartbeat_installation_work($1,$2,$3)", tenant, work, second!.Value));
        await Exec(owner, "UPDATE platform.installations SET phase='uninstalled' WHERE tenant_id=$1", tenant);
        Assert.Equal(false, await Exec(admin, "SELECT platform.heartbeat_installation_work($1,$2,$3)", tenant, work, second.Value));
    }
}
