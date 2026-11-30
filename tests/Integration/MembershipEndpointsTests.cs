using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;
using Xunit.Abstractions;

namespace Integration;

public sealed class MembershipEndpointsTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly PostgresFixture db = new();
    private FakeOidcIssuer issuer = null!;
    private ApiFactory factory = null!;
    private HttpClient client = null!;
    private readonly Guid tenant = Guid.NewGuid(), otherTenant = Guid.NewGuid(), owner = Guid.NewGuid(), agent = Guid.NewGuid(), other = Guid.NewGuid();
    public async Task InitializeAsync()
    {
        await db.InitializeAsync(); issuer = await FakeOidcIssuer.StartAsync();
        await using var c = new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync();
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(c, p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        await context.Database.MigrateAsync(); await DatabaseRoleGrants.ApplyAsync(c, db.ApplicationRole, CancellationToken.None);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO platform.tenants VALUES (@tenant,'A','active',now()),(@otherTenant,'B','active',now());
            INSERT INTO platform.memberships VALUES (@tenant,@owner,@issuer,'owner','owner','active',1),(@tenant,@agent,@issuer,'agent','agent','inactive',1),(@otherTenant,@other,@issuer,'other','owner','active',1);
            INSERT INTO platform.staff_bindings VALUES (@issuer,'owner','active','ticket'),(@issuer,'agent','active','ticket');
            """, c);
        cmd.Parameters.AddWithValue("tenant",tenant); cmd.Parameters.AddWithValue("otherTenant",otherTenant); cmd.Parameters.AddWithValue("owner",owner); cmd.Parameters.AddWithValue("agent",agent); cmd.Parameters.AddWithValue("other",other); cmd.Parameters.AddWithValue("issuer",issuer.Issuer.AbsoluteUri); await cmd.ExecuteNonQueryAsync();
        factory = new ApiFactory(new Dictionary<string,string?> { ["ConnectionStrings:Platform"] = db.ApplicationConnectionString, ["Oidc:Issuer"] = issuer.Issuer.AbsoluteUri, ["Oidc:Audience"] = "crm-api", ["Oidc:MetadataAddress"] = new Uri(issuer.Issuer,".well-known/openid-configuration").AbsoluteUri, ["Oidc:AllowHttpLoopback"] = "true" });
        client = factory.CreateClient();
    }
    public async Task DisposeAsync() { client.Dispose(); await factory.DisposeAsync(); await issuer.DisposeAsync(); await db.DisposeAsync(); }
    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string subject = "owner", string? body = null, string? match = null, Guid? selected = null)
    {
        using var req = new HttpRequestMessage(method,path); req.Headers.Authorization = new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject=subject, Role="owner" })); req.Headers.Add("X-Tenant-Id",(selected ?? tenant).ToString());
        if (body is not null) req.Content = new StringContent(body,Encoding.UTF8,"application/json");
        if (match is not null) req.Headers.TryAddWithoutValidation("If-Match",match);
        return await client.SendAsync(req);
    }
    private static async Task Problem(HttpResponseMessage response, HttpStatusCode code, string reason)
    {
        Assert.Equal(code,response.StatusCode); Assert.Equal("application/problem+json",response.Content.Headers.ContentType!.MediaType);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync()); Assert.Equal(reason,json.RootElement.GetProperty("reasonToken").GetString()); Assert.Equal(response.Headers.GetValues("X-Correlation-Id").Single(),json.RootElement.GetProperty("correlationId").GetString());
    }
    [Fact]
    public async Task Membership_cutover_freeze_blocks_legacy_http_writes_for_selected_tenant()
    {
        await Execute(await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root, "infra/recovery/membership-cutover-freeze.sql")));
        await Execute($"SELECT membership_cutover.freeze('{tenant}')");
        using var denied = await Send(HttpMethod.Patch, $"/api/v1/memberships/{agent}", body:"{\"status\":\"active\"}", match:"\"v1\"");
        await Problem(denied, HttpStatusCode.ServiceUnavailable, "IDENTITY_STORE_UNAVAILABLE");
        Assert.Equal(1L, await Scalar($"SELECT version FROM platform.memberships WHERE id='{agent}'"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM audit.entries"));
        var frozenInvite = await Assert.ThrowsAsync<PostgresException>(() => Execute($"""
            INSERT INTO platform.invites(tenant_id,id,token_hash,email,normalized_email,role,created_at,expires_at)
            VALUES ('{tenant}',gen_random_uuid(),decode(repeat('01',32),'hex'),'a@example.test','a@example.test','agent',now(),now()+interval '24 hours')
            """));
        Assert.Equal("MEMBERSHIP_CUTOVER_FROZEN", frozenInvite.MessageText);
        var frozenDelete = await Assert.ThrowsAsync<PostgresException>(() => Execute($"DELETE FROM platform.memberships WHERE tenant_id='{tenant}'"));
        Assert.Equal("MEMBERSHIP_CUTOVER_FROZEN", frozenDelete.MessageText);
        Assert.Equal(0L, await Scalar($"""
            SELECT count(*) FROM pg_roles WHERE rolname='{db.ApplicationRole}' AND
              (has_schema_privilege(oid,'membership_cutover','USAGE') OR
               has_function_privilege(oid,'membership_cutover.freeze(uuid)','EXECUTE') OR
               has_table_privilege(oid,'platform.memberships','TRUNCATE') OR
               has_table_privilege(oid,'platform.invites','TRUNCATE'))
            """));
        var newMember = Guid.NewGuid();
        await Execute($"INSERT INTO platform.memberships VALUES ('{otherTenant}','{newMember}','{issuer.Issuer.AbsoluteUri}','new','agent','active',1)");
        Assert.Equal(1L, await Scalar($"SELECT count(*) FROM platform.memberships WHERE id='{newMember}'"));
    }

    [Fact]
    public async Task Membership_cutover_orders_existing_writers_and_rolls_back_on_second_table_timeout()
    {
        await Execute(await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root, "infra/recovery/membership-cutover-freeze.sql")));
        await using var blocker = new NpgsqlConnection(db.MigrationConnectionString);
        await using var freezer = new NpgsqlConnection(db.MigrationConnectionString);
        await using var lateWriter = new NpgsqlConnection(db.MigrationConnectionString);
        await Task.WhenAll(blocker.OpenAsync(), freezer.OpenAsync(), lateWriter.OpenAsync());

        async Task Run(NpgsqlConnection connection, string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        var freeze = $"SELECT membership_cutover.freeze('{tenant}')";
        var change = $"UPDATE platform.memberships SET version=version+1 WHERE tenant_id='{tenant}' AND id='{agent}'";
        await using (var holdInvites = await blocker.BeginTransactionAsync())
        {
            await Run(blocker, "LOCK TABLE platform.invites IN ROW EXCLUSIVE MODE");
            await using var attempt = await freezer.BeginTransactionAsync();
            await Run(freezer, "SET LOCAL lock_timeout='250ms'");
            var timeout = await Assert.ThrowsAsync<PostgresException>(() => Run(freezer, freeze));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, timeout.SqlState);
            await attempt.RollbackAsync();
            Assert.Equal(0L, await Scalar($"SELECT count(*) FROM pg_trigger WHERE tgname='membership_cutover_{tenant:N}'"));
            await holdInvites.RollbackAsync();
        }

        await using var oldSnapshot = await lateWriter.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        await Run(lateWriter, "SELECT txid_current_snapshot()");
        await using var priorWrite = await blocker.BeginTransactionAsync();
        await Run(blocker, change);
        await using var cutover = await freezer.BeginTransactionAsync();
        var freezing = Run(freezer, freeze);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var observe = new NpgsqlCommand($"SELECT {blocker.ProcessID}=ANY(pg_blocking_pids({freezer.ProcessID}))", lateWriter);
            while (!Equals(true, await observe.ExecuteScalarAsync(deadline.Token)))
                await Task.Delay(25, deadline.Token);
        }
        finally
        {
            await priorWrite.CommitAsync();
            await freezing;
        }
        await cutover.CommitAsync();
        Assert.Equal(2L, await Scalar($"SELECT version FROM platform.memberships WHERE id='{agent}'"));
        var rejected = await Assert.ThrowsAsync<PostgresException>(() => Run(lateWriter,
            $"UPDATE platform.memberships SET version=version+1 WHERE tenant_id='{tenant}' AND id='{owner}'"));
        Assert.Equal("MEMBERSHIP_CUTOVER_FROZEN", rejected.MessageText);
        await oldSnapshot.RollbackAsync();
        Assert.Equal(1L, await Scalar($"SELECT version FROM platform.memberships WHERE id='{owner}'"));
    }

    [Fact]
    public async Task Membership_witness_waits_for_flush_after_async_commit()
    {
        await using var external = new PostgresFixture(durableCommits:true);
        await external.InitializeAsync();
        await using var writer = new NpgsqlConnection(external.AdminConnectionString);
        await using var observer = new NpgsqlConnection(external.AdminConnectionString);
        await using var verifier = new NpgsqlConnection(external.ApplicationConnectionString);
        await Task.WhenAll(writer.OpenAsync(),observer.OpenAsync(),verifier.OpenAsync());
        await PostgresFixture.ExecuteAsync(writer,await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/recovery/membership-baseline-witness.sql")));
        var role = PostgresFixture.Quote(external.ApplicationRole);
        await PostgresFixture.ExecuteAsync(writer,$"GRANT USAGE ON SCHEMA membership_witness TO {role}; GRANT EXECUTE ON FUNCTION membership_witness.matches(uuid,uuid,bytea) TO {role}");
        async Task<object?> Read(NpgsqlConnection connection,string sql)
        {
            await using var command = new NpgsqlCommand(sql,connection);
            return await command.ExecuteScalarAsync();
        }
        var stream = (Guid)(await Read(observer,"SELECT id FROM membership_witness.identity"))!;
        var args = $"'{stream}','{tenant}',decode(repeat('03',32),'hex')";
        var match = $"SELECT membership_witness.matches({args})";
        var walWriter = (int)(await Read(observer,"SELECT pid FROM pg_stat_activity WHERE backend_type='walwriter'"))!;
        await PostgresFixture.ExecuteAsync(writer,"CHECKPOINT");
        await PostgresFixture.ExecuteAsync(writer,"CREATE TABLE public.fixture_wal_flush (marker integer)");
        // Suspend only the WAL writer in this disposable, otherwise idle witness.
        Assert.Equal(0,(await external.Container.ExecAsync(["sh","-c","kill -STOP \"$1\"","wal-test",walWriter.ToString()])).ExitCode);
        try
        {
            await using (var transaction = await writer.BeginTransactionAsync())
            {
                await PostgresFixture.ExecuteAsync(writer,$"SELECT membership_witness.enroll({args})");
                Assert.Equal(false,await Read(verifier,match));
                await PostgresFixture.ExecuteAsync(writer,"SET CONSTRAINTS ALL IMMEDIATE");
                await PostgresFixture.ExecuteAsync(writer,"SET LOCAL synchronous_commit=off");
                await transaction.CommitAsync();
            }
            var observed = (string)(await Read(observer,$"SELECT pg_current_wal_insert_lsn()::text FROM membership_witness.baselines WHERE tenant='{tenant}'"))!;
            var durable = $"SELECT pg_current_wal_flush_lsn() >= '{observed}'::pg_lsn";
            Assert.Equal(false,await Read(observer,durable));
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(false,await Read(verifier,match));
            Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(2));
            Assert.Equal(false,await Read(observer,durable));

            var verifying = Read(verifier,match);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await using var activity = new NpgsqlCommand($"SELECT wait_event='PgSleep' FROM pg_stat_activity WHERE pid={verifier.ProcessID}",observer);
            while (!Equals(true,await activity.ExecuteScalarAsync(deadline.Token)))
                await Task.Delay(10,deadline.Token);
            // A synchronous commit from another backend flushes past the verifier's sampled LSN.
            await PostgresFixture.ExecuteAsync(writer,"INSERT INTO public.fixture_wal_flush VALUES (1)");
            Assert.Equal(true,await Read(observer,durable));
            Assert.Equal(true,await verifying);
        }
        finally
        {
            Assert.Equal(0,(await external.Container.ExecAsync(["sh","-c","kill -CONT \"$1\"","wal-test",walWriter.ToString()])).ExitCode);
        }
    }

    [Theory]
    [InlineData("fsync")]
    [InlineData("full_page_writes")]
    public async Task Membership_cutover_baseline_rejects_unsafe_witness(string setting)
    {
        await using var external = new PostgresFixture(disabledDurabilitySetting:setting);
        await external.InitializeAsync();
        await using var owner = new NpgsqlConnection(external.MigrationConnectionString);
        await owner.OpenAsync();
        await PostgresFixture.ExecuteAsync(owner,await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/recovery/membership-baseline-witness.sql")));
        await using var identity = new NpgsqlCommand("SELECT id FROM membership_witness.identity",owner);
        var stream = (Guid)(await identity.ExecuteScalarAsync())!;
        var arguments = $"'{stream}','{tenant}',decode(repeat('01',32),'hex')";
        async Task Denied(string function)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => PostgresFixture.ExecuteAsync(owner,$"SELECT membership_witness.{function}({arguments})"));
            Assert.Equal("MEMBERSHIP_WITNESS_DURABILITY_UNSAFE",error.MessageText);
        }
        await Denied("enroll");
        await PostgresFixture.ExecuteAsync(owner,"ALTER TABLE membership_witness.baselines DISABLE TRIGGER check_baseline_commit");
        await PostgresFixture.ExecuteAsync(owner,$"INSERT INTO membership_witness.baselines VALUES ('{tenant}',decode(repeat('01',32),'hex'))");
        await Denied("matches");
        await Execute(await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/recovery/membership-cutover-freeze.sql")));
        await Execute(await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/recovery/membership-baseline.sql")));
        await Execute($"SELECT membership_cutover.freeze('{tenant}')");
        foreach (var enroll in new[]{false,true})
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => MembershipBaseline.CheckAsync(db.MigrationConnectionString,
                external.MigrationConnectionString,tenant,stream,enroll,default));
            Assert.Equal("MEMBERSHIP_WITNESS_DURABILITY_UNSAFE",error.MessageText);
        }
    }

    [Fact]
    public async Task Membership_cutover_baseline_requires_frozen_rows_and_independent_confirmation()
    {
        await using var remote = new PostgresFixture(durableCommits:true);
        await remote.InitializeAsync();
        await Execute(await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root, "infra/recovery/membership-cutover-freeze.sql")));
        await Execute(await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root, "infra/recovery/membership-baseline.sql")));
        await using var installer = new NpgsqlConnection(remote.MigrationConnectionString);
        await installer.OpenAsync();
        await PostgresFixture.ExecuteAsync(installer,await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root, "infra/recovery/membership-baseline-witness.sql")));
        var witnessRole = PostgresFixture.Quote(remote.ApplicationRole);
        await PostgresFixture.ExecuteAsync(installer,$"GRANT USAGE ON SCHEMA membership_witness TO {witnessRole}; GRANT EXECUTE ON FUNCTION membership_witness.enroll(uuid,uuid,bytea),membership_witness.matches(uuid,uuid,bytea) TO {witnessRole}");
        await using var id = new NpgsqlCommand("SELECT id FROM membership_witness.identity",installer);
        var stream = (Guid)(await id.ExecuteScalarAsync())!;
        async Task<string> CreateReader(PostgresFixture fixture, string schema, string function)
        {
            await using var admin = new NpgsqlConnection(fixture.AdminConnectionString);
            await admin.OpenAsync();
            var password = Guid.NewGuid().ToString("N");
            const string reader = "baseline_reader";
            await PostgresFixture.ExecuteAsync(admin,$"""
                CREATE ROLE {reader} LOGIN PASSWORD '{password}';
                GRANT CONNECT ON DATABASE {PostgresFixture.Quote(fixture.DatabaseName)} TO {reader};
                GRANT USAGE ON SCHEMA {schema} TO {reader};
                GRANT EXECUTE ON FUNCTION {schema}.{function} TO {reader};
                """);
            return new NpgsqlConnectionStringBuilder(fixture.ApplicationConnectionString){Username=reader,Password=password}.ConnectionString;
        }
        async Task Deny(string profile, string sql)
        {
            await using var user = new NpgsqlConnection(profile);
            await user.OpenAsync();
            var error = await Assert.ThrowsAsync<PostgresException>(() => PostgresFixture.ExecuteAsync(user,sql));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);
        }
        var crm = await CreateReader(db,"membership_cutover","digest(uuid)");
        var verifier = await CreateReader(remote,"membership_witness","matches(uuid,uuid,bytea)");
        await Deny(crm,"SELECT * FROM platform.memberships");
        await Deny(crm,"SELECT * FROM platform.invites");
        await Deny(verifier,$"SELECT membership_witness.enroll('{stream}','{tenant}',decode(repeat('01',32),'hex'))");
        await Deny(verifier,"SELECT * FROM membership_witness.baselines");
        await PostgresFixture.ExecuteAsync(installer,"""
            CREATE FUNCTION membership_witness.fixture_durable() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF current_setting('synchronous_commit') <> 'on' THEN RAISE EXCEPTION 'fixture commit not durable'; END IF; RETURN NULL; END $$;
            CREATE CONSTRAINT TRIGGER fixture_durable AFTER INSERT ON membership_witness.baselines
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION membership_witness.fixture_durable();
            """);
        var witness = new NpgsqlConnectionStringBuilder(remote.ApplicationConnectionString){Options="-c synchronous_commit=off"}.ConnectionString;
        await using (var writer = new NpgsqlConnection(witness))
        {
            await writer.OpenAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            var arguments = $"'{stream}','{Guid.NewGuid()}',decode(repeat('02',32),'hex')";
            await PostgresFixture.ExecuteAsync(writer,$"SELECT membership_witness.enroll({arguments})");
            await using var premature = new NpgsqlCommand($"SELECT membership_witness.matches({arguments})",writer,transaction);
            Assert.Equal(false,await premature.ExecuteScalarAsync());
            await PostgresFixture.ExecuteAsync(writer,"SET LOCAL synchronous_commit=off");
            var error = await Assert.ThrowsAsync<PostgresException>(() => transaction.CommitAsync());
            Assert.Equal("MEMBERSHIP_WITNESS_DURABILITY_UNSAFE",error.MessageText);
        }
        Task<bool> Check(Guid t, bool enroll = false) =>
            MembershipBaseline.CheckAsync(crm,enroll ? witness : verifier,t,stream,enroll,default);
        Assert.False(await Check(tenant,true));
        await Execute($"""
            INSERT INTO platform.invites(tenant_id,id,token_hash,email,normalized_email,role,created_at,expires_at)
            VALUES ('{tenant}',gen_random_uuid(),decode(repeat('01',32),'hex'),'a@example.test','a@example.test','agent',now(),now()+interval '24 hours')
            """);
        var revokedOwner = Guid.NewGuid();
        await Execute($"INSERT INTO platform.memberships VALUES ('{tenant}','{revokedOwner}','{issuer.Issuer.AbsoluteUri}','former-owner','owner','active',1)");
        const string backup = "/tmp/membership-before-revocation.dump";
        Assert.Equal(0,(await db.Container.ExecAsync(["pg_dump","-U","postgres","-Fc","-f",backup,db.DatabaseName])).ExitCode);
        using (var revoke = await Send(HttpMethod.Patch,$"/api/v1/memberships/{revokedOwner}",body:"{\"status\":\"revoked\"}",match:"\"v1\""))
            Assert.Equal(HttpStatusCode.OK,revoke.StatusCode);
        await Execute($"SELECT membership_cutover.freeze('{tenant}')");
        Assert.False(await Check(tenant));
        var options = new NpgsqlConnectionStringBuilder(witness) { SslMode=SslMode.Disable, Pooling=false };
        await using (var proxy = await PostgresCommitDropProxy.StartAsync(options.Host,options.Port))
        {
            options.Host = "127.0.0.1";
            options.Port = proxy.Port;
            proxy.DropNextCommitAcknowledgement();
            await Assert.ThrowsAnyAsync<NpgsqlException>(() => MembershipBaseline.CheckAsync(crm,options.ConnectionString,tenant,stream,true,default));
            Assert.True(proxy.DroppedCommit);
        }
        Assert.True(await Check(tenant,true));
        Assert.True(await Check(tenant));
        await Execute($"SELECT membership_cutover.freeze('{otherTenant}')");
        Assert.False(await Check(otherTenant));
        Assert.True(await Check(otherTenant,true));
        Assert.False(await MembershipBaseline.CheckAsync(crm,witness,tenant,Guid.NewGuid(),false,default));
        using var denied = await Send(HttpMethod.Patch,$"/api/v1/memberships/{agent}",body:"{\"status\":\"active\"}",match:"\"v1\"");
        await Problem(denied,HttpStatusCode.ServiceUnavailable,"IDENTITY_STORE_UNAVAILABLE");
        // Trusted restore operator changes a row with the freeze off, then reenables it.
        await Execute($"ALTER TABLE platform.memberships DISABLE TRIGGER membership_cutover_{tenant:N}");
        Assert.False(await Check(tenant));
        await Execute($"UPDATE platform.memberships SET role='admin' WHERE id='{agent}'; ALTER TABLE platform.memberships ENABLE ALWAYS TRIGGER membership_cutover_{tenant:N}");
        Assert.False(await Check(tenant));
        Assert.False(await Check(tenant,true));
        Assert.True(await Check(otherTenant));
        await Execute($"ALTER TABLE platform.memberships DISABLE TRIGGER membership_cutover_{tenant:N}; UPDATE platform.memberships SET role='agent' WHERE id='{agent}'; ALTER TABLE platform.memberships ENABLE ALWAYS TRIGGER membership_cutover_{tenant:N}");
        Assert.True(await Check(tenant));
        await Execute($"ALTER TABLE platform.invites DISABLE TRIGGER membership_cutover_{tenant:N}; UPDATE platform.invites SET revoked_at=now() WHERE tenant_id='{tenant}'; ALTER TABLE platform.invites ENABLE ALWAYS TRIGGER membership_cutover_{tenant:N}");
        Assert.False(await Check(tenant));
        const string restoredDb = "membership_pre_revocation";
        Assert.Equal(0,(await db.Container.ExecAsync(["createdb","-U","postgres",restoredDb])).ExitCode);
        Assert.Equal(0,(await db.Container.ExecAsync(["pg_restore","--exit-on-error","-U","postgres","-d",restoredDb,backup])).ExitCode);
        var restored = new NpgsqlConnectionStringBuilder(db.MigrationConnectionString) { Database=restoredDb }.ConnectionString;
        Assert.False(await MembershipBaseline.CheckAsync(restored,witness,tenant,stream,false,default));
        await using (var clone = new NpgsqlConnection(restored))
        {
            await clone.OpenAsync();
            await PostgresFixture.ExecuteAsync(clone,$"SELECT membership_cutover.freeze('{tenant}')");
        }
        Assert.False(await MembershipBaseline.CheckAsync(restored,witness,tenant,stream,false,default));
        await remote.Container.StopAsync();
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => Check(otherTenant));
    }

    [Theory]
    [InlineData("tenant-list")]
    [InlineData("membership-list")]
    [InlineData("membership-get")]
    [InlineData("membership-patch")]
    public async Task Same_audience_id_token_cannot_authorize_identity_routes(string route)
    {
        var path = route switch {
            "tenant-list" => "/api/v1/tenants",
            "membership-list" => "/api/v1/memberships",
            _ => $"/api/v1/memberships/{agent}"
        };
        using var request = new HttpRequestMessage(route == "membership-patch" ? HttpMethod.Patch : HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.IssueToken(new() { Subject = "owner", PayloadType = "ID" }));
        request.Headers.Add("X-Tenant-Id", tenant.ToString());
        if (route == "membership-patch") { request.Headers.TryAddWithoutValidation("If-Match", "\"v1\""); request.Content = new StringContent("{\"status\":\"active\"}", Encoding.UTF8, "application/json"); }
        using var response = await client.SendAsync(request);
        await Problem(response, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED");
    }
    [Theory]
    [InlineData("tenant-list")]
    [InlineData("membership-list")]
    [InlineData("membership-get")]
    [InlineData("membership-patch")]
    public async Task Consumer_rejects_missing_or_ambiguous_access_token_type(string route)
    {
        var path = route switch { "tenant-list" => "/api/v1/tenants", "membership-list" => "/api/v1/memberships", _ => $"/api/v1/memberships/{agent}" };
        foreach (var options in new[] {
            new FakeTokenOptions { Subject = "owner", PayloadType = null },
            new FakeTokenOptions { Subject = "owner", PayloadType = new[] { "Bearer" } },
            new FakeTokenOptions { Subject = "owner", DuplicatePayloadType = true } })
        {
            using var request = new HttpRequestMessage(route == "membership-patch" ? HttpMethod.Patch : HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.IssueToken(options));
            request.Headers.Add("X-Tenant-Id", tenant.ToString());
            if (route == "membership-patch") { request.Headers.TryAddWithoutValidation("If-Match", "\"v1\""); request.Content = new StringContent("{\"status\":\"active\"}", Encoding.UTF8, "application/json"); }
            using var response = await client.SendAsync(request);
            await Problem(response, HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED");
        }
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM audit.entries"));
    }
    [Fact]
    public async Task Owner_reads_tenant_membership_with_revoked_mapping_and_etag()
    {
        using var response=await Send(HttpMethod.Get,$"/api/v1/memberships/{agent}"); Assert.Equal(HttpStatusCode.OK,response.StatusCode); Assert.Equal("\"v1\"",response.Headers.ETag!.ToString());
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync()); Assert.Equal(agent,json.RootElement.GetProperty("id").GetGuid()); Assert.Equal("revoked",json.RootElement.GetProperty("status").GetString());
    }
    [Fact]
    public async Task Patch_changes_role_and_status_with_version_and_audit()
    {
        using var response=await Send(HttpMethod.Patch,$"/api/v1/memberships/{agent}",body:"{\"role\":\"admin\",\"status\":\"active\"}",match:"\"v1\"");
        Assert.Equal(HttpStatusCode.OK,response.StatusCode); Assert.Equal("\"v2\"",response.Headers.ETag!.ToString());
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync()); Assert.Equal("admin",json.RootElement.GetProperty("role").GetString()); Assert.Equal("active",json.RootElement.GetProperty("status").GetString());
        await using var c=new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync(); await using var cmd=new NpgsqlCommand("SELECT count(*) FROM audit.entries WHERE tenant_id=@tenant AND target_id=@id",c); cmd.Parameters.AddWithValue("tenant",tenant); cmd.Parameters.AddWithValue("id",agent); Assert.Equal(1L,await cmd.ExecuteScalarAsync());
    }

    private async Task Execute(string sql)
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync(); await using var cmd=new NpgsqlCommand(sql,c); await cmd.ExecuteNonQueryAsync();
    }
    private async Task<long> Scalar(string sql)
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString); await c.OpenAsync(); await using var cmd=new NpgsqlCommand(sql,c); return (long)(await cmd.ExecuteScalarAsync())!;
    }
    [Fact]
    public async Task List_keyset_and_cross_tenant_access_fail_closed()
    {
        using var first=await Send(HttpMethod.Get,"/api/v1/memberships?limit=1"); Assert.Equal(HttpStatusCode.OK,first.StatusCode);
        using var page=JsonDocument.Parse(await first.Content.ReadAsStringAsync()); var firstId=Assert.Single(page.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid(); var cursor=page.RootElement.GetProperty("nextCursor").GetString(); Assert.NotNull(cursor);
        using var second=await Send(HttpMethod.Get,"/api/v1/memberships?limit=1&cursor="+cursor); Assert.Equal(HttpStatusCode.OK,second.StatusCode);
        using var page2=JsonDocument.Parse(await second.Content.ReadAsStringAsync()); Assert.NotEqual(firstId,Assert.Single(page2.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid()); Assert.Equal(JsonValueKind.Null,page2.RootElement.GetProperty("nextCursor").ValueKind);
        using var invalid=await Send(HttpMethod.Get,"/api/v1/memberships?cursor=bad"); await Problem(invalid,HttpStatusCode.BadRequest,"CURSOR_INVALID");
        using var cross=await Send(HttpMethod.Get,$"/api/v1/memberships/{other}"); await Problem(cross,HttpStatusCode.NotFound,"NOT_FOUND");
        using var badLimit=await Send(HttpMethod.Get,"/api/v1/memberships?limit=0"); await Problem(badLimit,HttpStatusCode.BadRequest,"REQUEST_INVALID");
        using var duplicate=await Send(HttpMethod.Get,"/api/v1/memberships?limit=1&limit=2"); await Problem(duplicate,HttpStatusCode.BadRequest,"REQUEST_INVALID");
        await Execute($"UPDATE platform.memberships SET status='active' WHERE tenant_id='{tenant}' AND id='{agent}'");
        using var denied=await Send(HttpMethod.Get,"/api/v1/memberships",subject:"agent"); await Problem(denied,HttpStatusCode.Forbidden,"INSUFFICIENT_SCOPE");
    }
    [Fact]
    public async Task Preconditions_bad_body_owner_rules_and_noop_are_fail_closed()
    {
        var path=$"/api/v1/memberships/{agent}";
        using (var response=await Send(HttpMethod.Patch,path,body:"{\"role\":\"admin\"}")) await Problem(response,(HttpStatusCode)428,"PRECONDITION_REQUIRED");
        foreach (var match in new[]{"*","W/\"v1\"","\"v1\",\"v2\"","\"v0\"","\"v9223372036854775808\""})
        { using var response=await Send(HttpMethod.Patch,path,body:"{\"role\":\"admin\"}",match:match); await Problem(response,HttpStatusCode.BadRequest,"PRECONDITION_INVALID"); }
        using (var response=await Send(HttpMethod.Patch,path,body:"{\"role\":\"admin\"}",match:"\"v2\"")) await Problem(response,HttpStatusCode.PreconditionFailed,"VERSION_CONFLICT");
        foreach (var body in new[]{"{}","{","[]","{\"role\":null}","{\"unknown\":\"x\"}","{\"status\":\"inactive\"}","{\"role\":\"admin\",\"role\":\"agent\"}","{\"\\uD800\":\"x\"}","{\"role\":\"\\uD800\"}"})
        { using var response=await Send(HttpMethod.Patch,path,body:body,match:"\"v1\""); await Problem(response,HttpStatusCode.BadRequest,"REQUEST_INVALID"); }
        using (var response=await Send(HttpMethod.Patch,path,body:"{\"role\":\"owner\"}",match:"\"v1\"")) await Problem(response,HttpStatusCode.Conflict,"OWNER_INVARIANT");
        using (var response=await Send(HttpMethod.Patch,$"/api/v1/memberships/{owner}",body:"{\"status\":\"revoked\"}",match:"\"v1\"")) await Problem(response,HttpStatusCode.Conflict,"OWNER_INVARIANT");
        using (var response=await Send(HttpMethod.Patch,path,body:"{\"status\":\"revoked\"}",match:"\"v1\"")) { Assert.Equal(HttpStatusCode.OK,response.StatusCode); Assert.Equal("\"v1\"",response.Headers.ETag!.ToString()); }
        Assert.Equal(0L,await Scalar("SELECT count(*) FROM audit.entries"));
        using (var response=await Send(HttpMethod.Patch,$"/api/v1/memberships/{other}",body:"{\"role\":\"admin\"}",match:"\"v1\"")) await Problem(response,HttpStatusCode.NotFound,"NOT_FOUND");
    }
    [Fact]
    public async Task Concurrent_same_version_one_wins_and_audits_once()
    {
        var path=$"/api/v1/memberships/{agent}";
        var calls=await Task.WhenAll(Send(HttpMethod.Patch,path,body:"{\"role\":\"admin\"}",match:"\"v1\""),Send(HttpMethod.Patch,path,body:"{\"status\":\"active\"}",match:"\"v1\""));
        try { Assert.Equal(new[]{HttpStatusCode.OK,HttpStatusCode.PreconditionFailed},calls.Select(x=>x.StatusCode).Order().ToArray()); }
        finally { foreach(var r in calls) r.Dispose(); }
        Assert.Equal(1L,await Scalar("SELECT count(*) FROM audit.entries"));
    }
    [Fact]
    public async Task Audit_failure_rolls_back_patch()
    {
        await Execute("CREATE FUNCTION audit.reject_membership_test() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'forced audit failure'; END $$; CREATE TRIGGER reject_membership_test BEFORE INSERT ON audit.entries FOR EACH ROW EXECUTE FUNCTION audit.reject_membership_test()");
        using var response=await Send(HttpMethod.Patch,$"/api/v1/memberships/{agent}",body:"{\"status\":\"active\"}",match:"\"v1\""); await Problem(response,HttpStatusCode.ServiceUnavailable,"IDENTITY_STORE_UNAVAILABLE");
        Assert.Equal(1L,await Scalar($"SELECT version FROM platform.memberships WHERE id='{agent}'")); Assert.Equal(0L,await Scalar("SELECT count(*) FROM audit.entries"));
    }
    [Fact]
    public async Task Self_revocation_requires_another_owner_and_then_denies_requests()
    {
        var secondOwner=Guid.NewGuid(); await Execute($"INSERT INTO platform.memberships VALUES ('{tenant}','{secondOwner}','{issuer.Issuer.AbsoluteUri}','otherowner','owner','active',1)");
        using (var response=await Send(HttpMethod.Patch,$"/api/v1/memberships/{owner}",body:"{\"status\":\"revoked\"}",match:"\"v1\"")) Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        using var denied=await Send(HttpMethod.Get,"/api/v1/memberships"); await Problem(denied,HttpStatusCode.Forbidden,"TENANT_ACCESS_DENIED");
    }

    [Fact]
    public async Task Concurrent_cross_revocations_keep_one_active_owner()
    {
        var second=Guid.NewGuid(); await Execute($"INSERT INTO platform.memberships VALUES ('{tenant}','{second}','{issuer.Issuer.AbsoluteUri}','owner2','owner','active',1); INSERT INTO platform.staff_bindings VALUES ('{issuer.Issuer.AbsoluteUri}','owner2','active','ticket')");
        var responses=await Task.WhenAll(Send(HttpMethod.Patch,$"/api/v1/memberships/{second}",body:"{\"status\":\"revoked\"}",match:"\"v1\""),Send(HttpMethod.Patch,$"/api/v1/memberships/{owner}",subject:"owner2",body:"{\"status\":\"revoked\"}",match:"\"v1\""));
        try { Assert.Single(responses,x=>x.StatusCode==HttpStatusCode.OK); Assert.Single(responses,x=>x.StatusCode==HttpStatusCode.Forbidden || x.StatusCode==HttpStatusCode.Conflict); }
        finally { foreach(var r in responses) r.Dispose(); }
        Assert.Equal(1L,await Scalar($"SELECT count(*) FROM platform.memberships WHERE tenant_id='{tenant}' AND role='owner' AND status='active'"));
        Assert.Equal(1L,await Scalar("SELECT count(*) FROM audit.entries"));
    }
    [Theory]
    [InlineData(2,HttpStatusCode.OK,3,"40P01")]
    [InlineData(3,HttpStatusCode.ServiceUnavailable,3,"40P01")]
    [InlineData(1,HttpStatusCode.OK,2,"40001")]
    public async Task Deadlock_retries_reauthorize_and_rollback_whole_attempt(int failures,HttpStatusCode expected,int calls,string sqlState)
    {
        await Execute($"CREATE SEQUENCE audit.retry_test; CREATE FUNCTION audit.fail_retry_test() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF nextval('audit.retry_test') <= {failures} THEN RAISE EXCEPTION USING ERRCODE='{sqlState}', MESSAGE='forced retry'; END IF; RETURN NEW; END $$; CREATE TRIGGER fail_retry_test BEFORE UPDATE ON platform.memberships FOR EACH ROW EXECUTE FUNCTION audit.fail_retry_test()");
        using var response=await Send(HttpMethod.Patch,$"/api/v1/memberships/{agent}",body:"{{\"status\":\"active\"}}".Replace("{{","{").Replace("}}","}"),match:"\"v1\"");
        Assert.Equal(expected,response.StatusCode); Assert.Equal((long)calls,await Scalar("SELECT last_value FROM audit.retry_test"));
        Assert.Equal(expected==HttpStatusCode.OK ? 1L : 0L,await Scalar("SELECT count(*) FROM audit.entries"));
        Assert.Equal(expected==HttpStatusCode.OK ? 2L : 1L,await Scalar($"SELECT version FROM platform.memberships WHERE id='{agent}'"));
    }
    [Fact]
    public async Task Legacy_subject_outside_contract_is_not_truncated_or_mutated()
    {
        await Execute($"UPDATE platform.memberships SET subject=repeat('s',257) WHERE id='{agent}'");
        using (var response=await Send(HttpMethod.Get,$"/api/v1/memberships/{agent}")) await Problem(response,HttpStatusCode.ServiceUnavailable,"IDENTITY_STORE_UNAVAILABLE");
        using (var response=await Send(HttpMethod.Patch,$"/api/v1/memberships/{agent}",body:"{\"status\":\"active\"}",match:"\"v1\"")) await Problem(response,HttpStatusCode.ServiceUnavailable,"IDENTITY_STORE_UNAVAILABLE");
        Assert.Equal(1L,await Scalar($"SELECT version FROM platform.memberships WHERE id='{agent}'"));
    }

    [Fact]
    public async Task Contract_responses_and_etags_are_captured_from_real_http()
    {
        await Execute($"UPDATE platform.memberships SET status='active' WHERE id='{agent}'");
        async Task Capture(HttpResponseMessage response, int expected, string kind)
        {
            using(response) { Assert.Equal(expected,(int)response.StatusCode); var body=await response.Content.ReadAsStringAsync(); output.WriteLine("MEMBERSHIP_CONTRACT:"+JsonSerializer.Serialize(new { status=expected, kind, body=JsonDocument.Parse(body).RootElement, etag=response.Headers.ETag?.ToString() })); }
        }
        await Capture(await Send(HttpMethod.Get,$"/api/v1/memberships/{agent}"),200,"membership");
        await Capture(await Send(HttpMethod.Get,"/api/v1/memberships"),200,"page");
        await Capture(await Send(HttpMethod.Patch,$"/api/v1/memberships/{agent}",body:"{}",match:"\"v1\""),400,"problem");
        await Capture(await Send(HttpMethod.Get,"/api/v1/memberships",subject:"agent"),403,"problem");
        await Capture(await Send(HttpMethod.Get,$"/api/v1/memberships/{other}"),404,"problem");
        await Capture(await Send(HttpMethod.Patch,$"/api/v1/memberships/{owner}",body:"{\"status\":\"revoked\"}",match:"\"v1\""),409,"problem");
        await Capture(await Send(HttpMethod.Patch,$"/api/v1/memberships/{agent}",body:"{\"status\":\"active\"}",match:"\"v2\""),412,"problem");
        await Capture(await Send(HttpMethod.Patch,$"/api/v1/memberships/{agent}",body:"{\"status\":\"active\"}"),428,"problem");
        await Capture(await Send(HttpMethod.Patch,$"/api/v1/memberships/{agent}",body:"{\"role\":\"admin\"}",match:"\"v1\""),200,"membership");
    }

    [Fact]
    public async Task Header_validation_and_cursor_tenant_binding()
    {
        using var missing=new HttpRequestMessage(HttpMethod.Get,"/api/v1/memberships"); missing.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new(){Subject="owner"}));
        using (var response=await client.SendAsync(missing)) await Problem(response,HttpStatusCode.BadRequest,"TENANT_CONTEXT_INVALID");
        using var duplicate=new HttpRequestMessage(HttpMethod.Get,"/api/v1/memberships"); duplicate.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new(){Subject="owner"})); duplicate.Headers.TryAddWithoutValidation("X-Tenant-Id",new[]{tenant.ToString(),otherTenant.ToString()});
        using (var response=await client.SendAsync(duplicate)) await Problem(response,HttpStatusCode.BadRequest,"TENANT_CONTEXT_INVALID");
        var cursor=Platform.Api.Identity.MembershipCursor.Encode(otherTenant,other);
        using (var response=await Send(HttpMethod.Get,"/api/v1/memberships?cursor="+cursor)) await Problem(response,HttpStatusCode.BadRequest,"CURSOR_INVALID");
        using var request=new HttpRequestMessage(HttpMethod.Patch,$"/api/v1/memberships/{agent}"); request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new(){Subject="owner"})); request.Headers.Add("X-Tenant-Id",tenant.ToString()); request.Headers.TryAddWithoutValidation("If-Match",new[]{"\"v1\"","\"v2\""}); request.Content=new StringContent("{\"role\":\"admin\"}",Encoding.UTF8,"application/json");
        using var bad=await client.SendAsync(request); await Problem(bad,HttpStatusCode.BadRequest,"PRECONDITION_INVALID");
    }
    [Fact]
    public async Task Admin_can_read_and_update_but_cannot_change_owner_role()
    {
        await Execute($"UPDATE platform.memberships SET status='active',role='admin' WHERE id='{agent}'");
        using (var response=await Send(HttpMethod.Get,"/api/v1/memberships",subject:"agent")) Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        using (var response=await Send(HttpMethod.Patch,$"/api/v1/memberships/{owner}",subject:"agent",body:"{\"role\":\"agent\"}",match:"\"v1\"")) await Problem(response,HttpStatusCode.Conflict,"OWNER_INVARIANT");
        using (var response=await Send(HttpMethod.Patch,$"/api/v1/memberships/{agent}",subject:"agent",body:"{\"role\":\"operator\"}",match:"\"v1\"")) Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        using var denied=await Send(HttpMethod.Get,"/api/v1/memberships",subject:"agent"); await Problem(denied,HttpStatusCode.Forbidden,"INSUFFICIENT_SCOPE");
    }
    [Fact]
    public async Task Previously_revoked_owner_can_be_reactivated_without_changing_role()
    {
        var target=Guid.NewGuid(); await Execute($"INSERT INTO platform.memberships VALUES ('{tenant}','{target}','{issuer.Issuer.AbsoluteUri}','exowner','owner','inactive',1)");
        using var response=await Send(HttpMethod.Patch,$"/api/v1/memberships/{target}",body:"{\"status\":\"active\"}",match:"\"v1\""); Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync()); Assert.Equal("owner",json.RootElement.GetProperty("role").GetString()); Assert.Equal("active",json.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Signed_service_with_owner_membership_but_no_verified_staff_binding_is_denied()
    {
        var service=Guid.NewGuid(); await Execute($"INSERT INTO platform.memberships VALUES ('{tenant}','{service}','{issuer.Issuer.AbsoluteUri}','service','owner','active',1)");
        using var response=await Send(HttpMethod.Get,"/api/v1/memberships",subject:"service"); await Problem(response,HttpStatusCode.Forbidden,"TENANT_ACCESS_DENIED");
    }

    [Fact]
    public async Task Owner_role_field_is_invalid_even_when_request_also_revokes_existing_owner()
    {
        var second=Guid.NewGuid(); await Execute($"INSERT INTO platform.memberships VALUES ('{tenant}','{second}','{issuer.Issuer.AbsoluteUri}','second','owner','active',1)");
        using var response=await Send(HttpMethod.Patch,$"/api/v1/memberships/{owner}",body:"{\"role\":\"owner\",\"status\":\"revoked\"}",match:"\"v1\"");
        await Problem(response,HttpStatusCode.BadRequest,"REQUEST_INVALID");
        Assert.Equal(1L,await Scalar($"SELECT version FROM platform.memberships WHERE id='{owner}'"));
        Assert.Equal(1L,await Scalar($"SELECT count(*) FROM platform.memberships WHERE id='{owner}' AND role='owner' AND status='active'"));
        Assert.Equal(0L,await Scalar("SELECT count(*) FROM audit.entries"));
    }

    [Fact]
    public async Task Actual_reader_writer_deadlock_rolls_back_one_transaction_and_patch_remains_atomic()
    {
        await using var admin = new NpgsqlConnection(db.AdminConnectionString); await admin.OpenAsync();
        await using var tx = await admin.BeginTransactionAsync();
        await using (var setup = new NpgsqlCommand("SET LOCAL deadlock_timeout='50ms'; SELECT id FROM platform.memberships WHERE id=@id FOR SHARE",admin,tx))
        { setup.Parameters.AddWithValue("id",agent); await setup.ExecuteNonQueryAsync(); }
        var patch = Send(HttpMethod.Patch,$"/api/v1/memberships/{agent}",body:"{\"status\":\"active\"}",match:"\"v1\"");
        await using var observer = new NpgsqlConnection(db.AdminConnectionString); await observer.OpenAsync();
        var waiting = false;
        for(var i=0; i<100 && !waiting; i++)
        {
            await using var probe=new NpgsqlCommand("SELECT EXISTS (SELECT FROM pg_stat_activity WHERE wait_event_type='Lock' AND query LIKE '%platform.update_membership%')",observer);
            waiting = (bool)(await probe.ExecuteScalarAsync())!;
            if (!waiting) await Task.Delay(50);
        }
        Assert.True(waiting,"PATCH did not wait for the reader lock");
        var victimWasReader=false;
        try
        {
            await using var cross=new NpgsqlCommand("UPDATE platform.memberships SET role=role WHERE id=@id",admin,tx); cross.Parameters.AddWithValue("id",owner);
            await cross.ExecuteNonQueryAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await tx.CommitAsync();
        }
        catch (PostgresException ex) when (ex.SqlState == "40P01") { victimWasReader=true; await tx.RollbackAsync(); }
        using var response=await patch.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        Assert.Equal(2L,await Scalar($"SELECT version FROM platform.memberships WHERE id='{agent}'"));
        Assert.Equal(1L,await Scalar("SELECT count(*) FROM audit.entries"));
        Assert.Equal(1L,await Scalar($"SELECT count(*) FROM platform.memberships WHERE id='{agent}' AND status='active'"));
        _ = victimWasReader; // Either PostgreSQL victim is safe: API retries or reader rolls back.
    }

    [Fact]
    public async Task Connection_lost_during_commit_is_not_retried()
    {
        await Execute("CREATE SEQUENCE audit.commit_attempts");
        await using (var admin=new NpgsqlConnection(db.AdminConnectionString))
        {
            await admin.OpenAsync();
            await using var setup=new NpgsqlCommand("""
                CREATE FUNCTION audit.terminate_commit_test() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
                BEGIN
                    PERFORM pg_catalog.nextval('audit.commit_attempts');
                    PERFORM pg_catalog.pg_terminate_backend(pg_catalog.pg_backend_pid());
                    RETURN NEW;
                END $$;
                CREATE CONSTRAINT TRIGGER terminate_commit_test AFTER INSERT ON audit.entries DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION audit.terminate_commit_test();
                """,admin);
            await setup.ExecuteNonQueryAsync();
        }
        using var response=await Send(HttpMethod.Patch,$"/api/v1/memberships/{agent}",body:"{\"status\":\"active\"}",match:"\"v1\"");
        await Problem(response,HttpStatusCode.ServiceUnavailable,"IDENTITY_STORE_UNAVAILABLE");
        Assert.Equal(1L,await Scalar("SELECT count(*) FROM audit.commit_attempts WHERE is_called AND last_value=1"));
        Assert.Equal(1L,await Scalar($"SELECT version FROM platform.memberships WHERE id='{agent}'"));
        Assert.Equal(0L,await Scalar("SELECT count(*) FROM audit.entries"));
    }

}
