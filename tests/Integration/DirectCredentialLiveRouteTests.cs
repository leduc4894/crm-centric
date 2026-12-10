using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Platform.Api.Operations;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectCredentialLiveRouteTests : DefinitionEndpointFixture
{
    [Fact]
    public async Task AuthorizedAdminCanSaveAndReadMetadataWithRealScopedIdentities()
    {
        string? capturedKey=null, capturedPath=null;
        var probeStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseProbe=0;
        var interruptProbe=0;
        await using var target=new ManifestHttpsFixture(async ctx=>
        {
            capturedKey=ctx.Request.Headers["X-API-Key"].ToString();
            capturedPath=ctx.Request.Path;
            if (Volatile.Read(ref interruptProbe)!=0)
            {
                ctx.Response.ContentLength=128;
                await ctx.Response.WriteAsync("partial"); await ctx.Response.Body.FlushAsync(); ctx.Abort(); return;
            }
            if (Volatile.Read(ref pauseProbe)!=0)
            { probeStarted.TrySetResult(); await releaseProbe.Task.WaitAsync(ctx.RequestAborted); }
            await ctx.Response.WriteAsync("ok");
        });
        await target.StartAsync();
        using var initial = await Send(HttpMethod.Post, "/api/v1/integrations/connections", """{"name":"Live","baseUrl":"https://demo.example.net/customer-input"}""", scope:"integrations.install");
        Assert.Equal(HttpStatusCode.Created, initial.StatusCode);
        using var document = JsonDocument.Parse(await initial.Content.ReadAsStringAsync());
        var connection = document.RootElement.GetProperty("id").GetGuid();
        await using var bao = new OpenBaoFixture();
        await bao.StartAsync(); await bao.InitializeAsync(); await bao.UnsealAsync();
        using var admin = bao.CreateOperatorClient();
        using (var m = await admin.PostAsJsonAsync("v1/sys/mounts/secret", new { type="kv", options=new { version="2" } })) m.EnsureSuccessStatusCode();
        using (var a = await admin.PostAsJsonAsync("v1/sys/auth/approle", new { type="approle" })) a.EnsureSuccessStatusCode();
        async Task<(string Id,string Wrap)> Role(string name, string path, string capability)
        {
            using (var p = await admin.PostAsJsonAsync("v1/sys/policies/acl/" + name, new { policy=$"path \"{path}\" {{ capabilities = [\"{capability}\"] }}" })) p.EnsureSuccessStatusCode();
            using (var r = await admin.PostAsJsonAsync("v1/auth/approle/role/" + name, new { token_policies=name,token_ttl=900,token_max_ttl=3600,secret_id_num_uses=1,secret_id_ttl=300 })) r.EnsureSuccessStatusCode();
            var id = await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/" + name + "/role-id");
            using var request = new HttpRequestMessage(HttpMethod.Post, "v1/auth/approle/role/" + name + "/secret-id"); request.Headers.Add("X-Vault-Wrap-TTL", "5m");
            using var reply = await admin.SendAsync(request); reply.EnsureSuccessStatusCode();
            var wrapped = await reply.Content.ReadFromJsonAsync<JsonElement>();
            return (id.GetProperty("data").GetProperty("role_id").GetString()!, wrapped.GetProperty("wrap_info").GetProperty("token").GetString()!);
        }
        var path = $"secret/data/direct/{tenant:D}/{connection:D}/*";
        var read = await Role("api-reader", path, "read");
        var write = await Role("api-writer", path, "create");
        var clean = await Role("api-cleaner", $"secret/destroy/direct/{tenant:D}/{connection:D}/*", "update");
        await using var relay=await PostWriteBaoRelay.StartAsync(bao);
        var login = "direct_api_" + Guid.NewGuid().ToString("N"); var password = Guid.NewGuid().ToString("N");
        await using (var root = new NpgsqlConnection(db.AdminConnectionString))
        {
            await root.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}", root);
            await cmd.ExecuteNonQueryAsync();
        }
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString)) { await owner.OpenAsync(); await DirectWorkerRoleGrants.ApplyAsync(owner, login, db.ApplicationRole, default); }
        var workerDb = new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=login, Password=password }.ConnectionString;
        var files = Directory.CreateTempSubdirectory("direct-live-route-");
        var fence = Directory.CreateDirectory(Path.Combine("/dev/shm", "direct-live-fence-" + Guid.NewGuid().ToString("N")));
        async Task Root(string command, params string[] args) => await ContainerImages.Docker(["run", "--rm", "--network", "none", "--user", "0:0", "--mount", $"type=bind,source={fence.FullName},target=/fence", "--entrypoint", "/bin/sh", ContainerImages.Pins["POSTGRES_IMAGE"], "-c", command, "sh", .. args]);
        await Root("chown 0:0 /fence && chmod 755 /fence && touch /fence/lock && chmod 644 /fence/lock");
        string Secret(string name, byte[] bytes) { var p=Path.Combine(files.FullName,name); File.WriteAllBytes(p,bytes); File.SetUnixFileMode(p,UnixFileMode.UserRead|UnixFileMode.UserWrite); return p; }
        string Text(string name, string value) => Secret(name, Encoding.UTF8.GetBytes(value));
        try
        {
            var config = new Dictionary<string,string?>
            {
                ["DirectConnections:LifecycleEnabled"]="true", ["ConnectionStrings:Platform"]=db.ApplicationConnectionString,
                ["Oidc:Issuer"]=Issuer, ["Oidc:Audience"]="crm-api", ["Oidc:MetadataAddress"]=new Uri(issuer.Issuer,".well-known/openid-configuration").AbsoluteUri,
                ["DirectCredentials:Worker:Enabled"]="true", ["DirectCredentials:Worker:DatabaseFile"]=Text("database",workerDb),
                ["DirectCredentials:Worker:FingerprintFile"]=Secret("mac",RandomNumberGenerator.GetBytes(32)),
                ["DirectCredentials:Worker:BaoOrigin"]=relay.Address.ToString(), ["DirectCredentials:Worker:AuthorityFile"]=Text("ca",relay.AuthorityPem),
                ["DirectCredentials:Worker:ReaderRole"]="api-reader", ["DirectCredentials:Worker:ReaderRoleIdFile"]=Text("reader-id",read.Id), ["DirectCredentials:Worker:ReaderWrapperFile"]=Text("reader-wrap",read.Wrap),
                ["DirectCredentials:Worker:WriterRole"]="api-writer", ["DirectCredentials:Worker:WriterRoleIdFile"]=Text("writer-id",write.Id), ["DirectCredentials:Worker:WriterWrapperFile"]=Text("writer-wrap",write.Wrap),
                ["DirectCredentials:Worker:CleanupRole"]="api-cleaner", ["DirectCredentials:Worker:CleanupRoleIdFile"]=Text("cleaner-id",clean.Id), ["DirectCredentials:Worker:CleanupWrapperFile"]=Text("cleaner-wrap",clean.Wrap),
                ["DirectCredentials:Worker:IntervalSeconds"]="30", ["DirectCredentials:Worker:FenceDirectory"]=fence.FullName,
                ["DirectCredentials:Worker:ProbeProfiles"]="https://demo.example.net /manifest"
            };
            await using var api = new ApiFactory(config);
            using var configured = api.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            { services.AddSingleton(target.Policy()); services.AddHostedService<DirectCredentialWorkerHost>(); }));
            using var client = configured.CreateClient();
            var host = configured.Services.GetServices<IHostedService>().OfType<DirectCredentialWorkerHost>().Single();
            await Root("printf 'crm-direct-restore-v1\\n%s\\n%s\\n' \"$1\" \"$2\" > /fence/grant && chmod 644 /fence/grant",host.RestoreChallenge!,new string('a',64));
            await Task.Delay(4000);
            var endpoint=$"https://localhost/api/v1/integrations/connections/{connection:D}";
            var key=Guid.NewGuid().ToString(); var secret=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            async Task<HttpResponseMessage> Call(HttpMethod method,string suffix,string? version=null,string? requestKey=null,string? body=null,string subject="owner",string? scope="integrations.install")
            {
                using var request = new HttpRequestMessage(method,endpoint+suffix);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject=subject, Role="owner", Scope=scope }));
                request.Headers.Add("X-Tenant-Id",tenant.ToString());
                if (version is not null) request.Headers.Add("If-Match",version);
                if (requestKey is not null) request.Headers.Add("Idempotency-Key",requestKey);
                if (body is not null) request.Content=new StringContent(body,Encoding.UTF8,"application/json");
                return await client.SendAsync(request);
            }
            var body=JsonSerializer.Serialize(new { slot="inbound-hmac", value=secret });
            var snapshot=await bao.SnapshotAsync();
            async Task Pg(params string[] args)
            {
                var r=await ContainerImages.Docker(false,["exec","-u","postgres",db.Container.Id,..args]); Assert.Equal(0,r.ExitCode);
            }
            await Pg("sh","-c","umask 077 && exec pg_dump -Fc -f /dev/shm/direct-http-race.dump \"$1\"","pg_dump",db.DatabaseName);
            var writing=Call(HttpMethod.Put,"/credentials/inbound-hmac","\"v1\"",key,body);
            if (await Task.WhenAny(relay.Written,writing,Task.Delay(TimeSpan.FromSeconds(30)))==writing)
            {
                using var early=await writing;
                Assert.Fail($"Request ended before Bao write: HTTP {(int)early.StatusCode}");
            }
            await relay.Written.WaitAsync(TimeSpan.FromSeconds(30));
            var exclusive=ContainerImages.Docker("run","--rm","--network","none","--user","0:0","--mount",$"type=bind,source={fence.FullName},target=/fence","--entrypoint","/usr/bin/flock",ContainerImages.Pins["POSTGRES_IMAGE"],"-x","/fence/lock","/bin/sh","-c","touch /fence/held; while [ ! -e /fence/release ]; do sleep 1; done");
            HttpResponseMessage response;
            try
            {
                await Task.Delay(1500); Assert.False(File.Exists(Path.Combine(fence.FullName,"held")));
                relay.Release(); response=await writing.WaitAsync(TimeSpan.FromSeconds(30));
                var deadline=DateTime.UtcNow.AddSeconds(20);
                while (!File.Exists(Path.Combine(fence.FullName,"held")) && DateTime.UtcNow<deadline) await Task.Delay(100);
                Assert.True(File.Exists(Path.Combine(fence.FullName,"held")));
                await Root("rm -f /fence/grant");
                await using var restoredBao=await bao.RestoreToIsolatedTargetAsync(snapshot); await restoredBao.UnsealAsync();
                await Pg("createdb","direct_http_race"); await Pg("pg_restore","--exit-on-error","-d","direct_http_race","/dev/shm/direct-http-race.dump");
                await using var restored=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Database="direct_http_race"}.ConnectionString); await restored.OpenAsync();
                var script=await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"infra/openbao/quarantine-restored-direct-credentials.sql"));
                await using (var quarantine=new NpgsqlCommand(script,restored)) await quarantine.ExecuteNonQueryAsync();
                await using (var check=new NpgsqlCommand("SELECT count(*) FROM integration.direct_credential_bindings WHERE status='active'",restored)) Assert.Equal(0L,await check.ExecuteScalarAsync());
                await Root("printf 'crm-direct-restore-v1\\n%s\\n%s\\n' \"$1\" \"$2\" > /fence/grant && chmod 644 /fence/grant",host.RestoreChallenge!,new string('a',64));
            }
            finally { relay.Release(); await Root("touch /fence/release"); await exclusive.WaitAsync(TimeSpan.FromSeconds(30)); CryptographicOperations.ZeroMemory(snapshot); }
            using (response)
            {
            Assert.Equal(HttpStatusCode.Accepted,response.StatusCode);
            Assert.Equal("no-store",response.Headers.CacheControl?.ToString());
            var responseBody=await response.Content.ReadAsStringAsync(); Assert.False(responseBody.Contains(secret,StringComparison.Ordinal));
            using var operation=JsonDocument.Parse(responseBody); var operationId=operation.RootElement.GetProperty("id").GetGuid();
            Assert.Equal("active",operation.RootElement.GetProperty("status").GetString());
            using var repeat=await Call(HttpMethod.Put,"/credentials/inbound-hmac","\"v1\"",key,body);
            Assert.Equal(HttpStatusCode.Accepted,repeat.StatusCode);
            using (var repeated=JsonDocument.Parse(await repeat.Content.ReadAsStringAsync())) Assert.Equal(operationId,repeated.RootElement.GetProperty("id").GetGuid());
            using var list=await Call(HttpMethod.Get,"/credentials"); Assert.Equal(HttpStatusCode.OK,list.StatusCode);
            Assert.Equal("\"v2\"",list.Headers.ETag?.ToString());
            var metadata=await list.Content.ReadAsStringAsync(); Assert.False(metadata.Contains(secret,StringComparison.Ordinal));
            using (var json=JsonDocument.Parse(metadata)) Assert.Single(json.RootElement.GetProperty("items").EnumerateArray());
            var beforeReadiness=relay.DirectRequests;
            using (var unauthorizedReadiness=await Call(HttpMethod.Post,"/credentials/inbound-hmac/test","\"v2\"",subject:"agent"))
                Assert.Equal(HttpStatusCode.Forbidden,unauthorizedReadiness.StatusCode);
            using (var missingVersion=await Call(HttpMethod.Post,"/credentials/inbound-hmac/test"))
                Assert.Equal((HttpStatusCode)428,missingVersion.StatusCode);
            using (var staleVersion=await Call(HttpMethod.Post,"/credentials/inbound-hmac/test","\"v1\""))
                Assert.Equal(HttpStatusCode.PreconditionFailed,staleVersion.StatusCode);
            using (var unexpectedBody=await Call(HttpMethod.Post,"/credentials/inbound-hmac/test","\"v2\"",body:"{}"))
                Assert.Equal(HttpStatusCode.BadRequest,unexpectedBody.StatusCode);
            Assert.Equal(beforeReadiness,relay.DirectRequests);
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();
                await using var grant=new NpgsqlCommand($"GRANT UPDATE (requests) ON integration.direct_credential_test_limits TO {PostgresFixture.Quote(db.ApplicationRole)}",owner);
                await grant.ExecuteNonQueryAsync();
            }
            using (var unsafeLimit=await Call(HttpMethod.Post,"/credentials/inbound-hmac/test","\"v2\""))
                Assert.Equal(HttpStatusCode.ServiceUnavailable,unsafeLimit.StatusCode);
            Assert.Equal(beforeReadiness,relay.DirectRequests);
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();
                await using var revokeGrant=new NpgsqlCommand($"REVOKE UPDATE (requests) ON integration.direct_credential_test_limits FROM {PostgresFixture.Quote(db.ApplicationRole)}",owner);
                await revokeGrant.ExecuteNonQueryAsync();
            }
            using (var readiness=await Call(HttpMethod.Post,"/credentials/inbound-hmac/test","\"v2\""))
            {
                Assert.Equal(HttpStatusCode.OK,readiness.StatusCode);
                Assert.Equal("no-store",readiness.Headers.CacheControl?.ToString());
                using var readinessBody=JsonDocument.Parse(await readiness.Content.ReadAsStringAsync());
                Assert.Equal("ready",readinessBody.RootElement.GetProperty("status").GetString());
            }
            var paused=relay.PauseNextRead();
            var pendingReadiness=Call(HttpMethod.Post,"/credentials/inbound-hmac/test","\"v2\"");
            await paused.Started.WaitAsync(TimeSpan.FromSeconds(20));
            var restore=ContainerImages.Docker("run","--rm","--network","none","--user","0:0","--mount",$"type=bind,source={fence.FullName},target=/fence","--entrypoint","/usr/bin/flock",ContainerImages.Pins["POSTGRES_IMAGE"],"-x","/fence/lock","/bin/sh","-c","touch /fence/test-held");
            try
            {
                await Task.Delay(1000); Assert.False(File.Exists(Path.Combine(fence.FullName,"test-held")));
            }
            finally { paused.Release(); }
            using (var readinessAfterPause=await pendingReadiness.WaitAsync(TimeSpan.FromSeconds(20))) Assert.Equal(HttpStatusCode.OK,readinessAfterPause.StatusCode);
            await restore.WaitAsync(TimeSpan.FromSeconds(20));
            byte[] originalFingerprint;
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync(); await using var tx=await owner.BeginTransactionAsync();
                await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
                await using (var get=new NpgsqlCommand("SELECT fingerprint FROM integration.direct_credential_operations WHERE tenant_id=$1 AND id=$2",owner,tx))
                { get.Parameters.AddWithValue(tenant); get.Parameters.AddWithValue(operationId); originalFingerprint=(byte[])(await get.ExecuteScalarAsync())!; }
                await using var corrupt=new NpgsqlCommand("UPDATE integration.direct_credential_operations SET fingerprint=$1 WHERE tenant_id=$2 AND id=$3",owner,tx);
                corrupt.Parameters.AddWithValue(new byte[32]); corrupt.Parameters.AddWithValue(tenant); corrupt.Parameters.AddWithValue(operationId); await corrupt.ExecuteNonQueryAsync(); await tx.CommitAsync();
            }
            using (var mismatch=await Call(HttpMethod.Post,"/credentials/inbound-hmac/test","\"v2\""))
            {
                Assert.Equal(HttpStatusCode.OK,mismatch.StatusCode);
                using var mismatchBody=JsonDocument.Parse(await mismatch.Content.ReadAsStringAsync());
                Assert.Equal("failed",mismatchBody.RootElement.GetProperty("status").GetString());
                Assert.Equal("DIRECT_CREDENTIAL_FINGERPRINT_MISMATCH",mismatchBody.RootElement.GetProperty("reasonToken").GetString());
            }
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync(); await using var tx=await owner.BeginTransactionAsync();
                await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
                await using var fix=new NpgsqlCommand("UPDATE integration.direct_credential_operations SET fingerprint=$1 WHERE tenant_id=$2 AND id=$3",owner,tx);
                fix.Parameters.AddWithValue(originalFingerprint); fix.Parameters.AddWithValue(tenant); fix.Parameters.AddWithValue(operationId); await fix.ExecuteNonQueryAsync(); await tx.CommitAsync();
            }
            using var poll=await Call(HttpMethod.Get,$"/credential-operations/{operationId:D}"); Assert.Equal(HttpStatusCode.OK,poll.StatusCode);
            var origin=Guid.NewGuid();
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync(); await using var tx=await owner.BeginTransactionAsync();
                await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
                await using var update=new NpgsqlCommand("UPDATE integration.direct_credential_operations SET state='failed',reason_token='DIRECT_CREDENTIAL_STALE',status_correlation=$1 WHERE tenant_id=$2 AND id=$3",owner,tx);
                update.Parameters.AddWithValue(origin); update.Parameters.AddWithValue(tenant); update.Parameters.AddWithValue(operationId); await update.ExecuteNonQueryAsync(); await tx.CommitAsync();
            }
            using (var failedPoll=await Call(HttpMethod.Get,$"/credential-operations/{operationId:D}"))
            {
                Assert.Equal(HttpStatusCode.OK,failedPoll.StatusCode);
                using var failedBody=JsonDocument.Parse(await failedPoll.Content.ReadAsStringAsync());
                Assert.Equal("failed",failedBody.RootElement.GetProperty("status").GetString());
                Assert.Equal("DIRECT_CREDENTIAL_STALE",failedBody.RootElement.GetProperty("reasonToken").GetString());
                Assert.Equal(origin,failedBody.RootElement.GetProperty("correlationId").GetGuid());
            }
            using (var otherActor=await Call(HttpMethod.Get,$"/credential-operations/{operationId:D}",subject:"admin")) Assert.Equal(HttpStatusCode.NotFound,otherActor.StatusCode);
            var retryCorrelation=Guid.NewGuid();
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync(); await using var tx=await owner.BeginTransactionAsync();
                await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
                await using var update=new NpgsqlCommand("UPDATE integration.direct_credential_operations SET state='retry_required',reason_token='DIRECT_CREDENTIAL_STORE_UNAVAILABLE',status_correlation=$1 WHERE tenant_id=$2 AND id=$3",owner,tx);
                update.Parameters.AddWithValue(retryCorrelation); update.Parameters.AddWithValue(tenant); update.Parameters.AddWithValue(operationId); await update.ExecuteNonQueryAsync(); await tx.CommitAsync();
            }
            using (var retryPoll=await Call(HttpMethod.Get,$"/credential-operations/{operationId:D}"))
            {
                Assert.Equal(HttpStatusCode.OK,retryPoll.StatusCode);
                using var retryBody=JsonDocument.Parse(await retryPoll.Content.ReadAsStringAsync());
                Assert.Equal("retry_required",retryBody.RootElement.GetProperty("status").GetString());
                Assert.Equal("DIRECT_CREDENTIAL_STORE_UNAVAILABLE",retryBody.RootElement.GetProperty("reasonToken").GetString());
                Assert.Equal(retryCorrelation,retryBody.RootElement.GetProperty("correlationId").GetGuid());
            }
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync(); await using var tx=await owner.BeginTransactionAsync();
                await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
                await using var update=new NpgsqlCommand("UPDATE integration.direct_credential_operations SET state='published',reason_token=NULL,status_correlation=NULL WHERE tenant_id=$1 AND id=$2",owner,tx);
                update.Parameters.AddWithValue(tenant); update.Parameters.AddWithValue(operationId); await update.ExecuteNonQueryAsync(); await tx.CommitAsync();
            }
            using var missing=await Call(HttpMethod.Get,$"/credential-operations/{Guid.NewGuid():D}"); Assert.Equal(HttpStatusCode.NotFound,missing.StatusCode);
            var traffic=relay.DirectRequests;
            using var unauthorized=await Call(HttpMethod.Put,"/credentials/inbound-hmac","\"v2\"",Guid.NewGuid().ToString(),body,subject:"agent"); Assert.Equal(HttpStatusCode.Forbidden,unauthorized.StatusCode);
            using var noScope=await Call(HttpMethod.Put,"/credentials/inbound-hmac","\"v2\"",Guid.NewGuid().ToString(),body,scope:null); Assert.Equal(HttpStatusCode.Forbidden,noScope.StatusCode);
            using var stale=await Call(HttpMethod.Put,"/credentials/inbound-hmac","\"v1\"",Guid.NewGuid().ToString(),body); Assert.Equal(HttpStatusCode.PreconditionFailed,stale.StatusCode);
            using var invalid=await Call(HttpMethod.Put,"/credentials/inbound-hmac","\"v2\"",Guid.NewGuid().ToString(),"{\"slot\":\"inbound-hmac\",\"value\":\"bad\"}"); Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);
            using var oversized=await Call(HttpMethod.Put,"/credentials/inbound-hmac","\"v2\"",Guid.NewGuid().ToString(),new string('x',32769)); Assert.Equal(HttpStatusCode.RequestEntityTooLarge,oversized.StatusCode);
            Assert.Equal(traffic,relay.DirectRequests);
            // Block list after its connection read, then publish another slot concurrently.
            const int advisoryKey=918237411;
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();
                await using (var replace=new NpgsqlCommand($"""
                    ALTER FUNCTION platform.list_direct_credentials(uuid,uuid,text,text) RENAME TO test_original_direct_credentials;
                    CREATE FUNCTION platform.list_direct_credentials(t uuid,conn uuid,iss text,sub text)
                    RETURNS TABLE(slot text,version bigint,status text,public_key_id text)
                    LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
                    BEGIN
                      PERFORM pg_advisory_xact_lock({advisoryKey});
                      RETURN QUERY SELECT * FROM platform.test_original_direct_credentials(t,conn,iss,sub);
                    END $f$;
                    REVOKE ALL ON FUNCTION platform.list_direct_credentials(uuid,uuid,text,text) FROM PUBLIC;
                    GRANT EXECUTE ON FUNCTION platform.list_direct_credentials(uuid,uuid,text,text) TO {PostgresFixture.Quote(db.ApplicationRole)};
                    """,owner)) await replace.ExecuteNonQueryAsync();
                await using (var hold=new NpgsqlCommand($"SELECT pg_advisory_lock({advisoryKey})",owner)) await hold.ExecuteNonQueryAsync();
                var pendingList=Call(HttpMethod.Get,"/credentials");
                try
                {
                    var deadline=DateTime.UtcNow.AddSeconds(15); var waiting=false;
                    while (!waiting && DateTime.UtcNow<deadline)
                    {
                        await using var query=new NpgsqlCommand($"SELECT EXISTS(SELECT FROM pg_catalog.pg_locks WHERE locktype='advisory' AND objid={advisoryKey} AND NOT granted)",owner);
                        waiting=(bool)(await query.ExecuteScalarAsync())!;
                        if (!waiting) await Task.Delay(100);
                    }
                    Assert.True(waiting);
                    using var outbound=await Call(HttpMethod.Put,"/credentials/outbound-api-key","\"v2\"",Guid.NewGuid().ToString(),"{\"slot\":\"outbound-api-key\",\"value\":\"token-example\"}");
                    Assert.Equal(HttpStatusCode.Accepted,outbound.StatusCode);
                }
                finally { await using var release=new NpgsqlCommand($"SELECT pg_advisory_unlock({advisoryKey})",owner); await release.ExecuteNonQueryAsync(); }
                using var concurrentList=await pendingList.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(HttpStatusCode.OK,concurrentList.StatusCode);
                using var concurrentBody=JsonDocument.Parse(await concurrentList.Content.ReadAsStringAsync());
                var count=concurrentBody.RootElement.GetProperty("items").GetArrayLength();
                Assert.True((concurrentList.Headers.ETag?.ToString(),count) is ("\"v2\"",1) or ("\"v3\"",2));
            }
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync(); await using var tx=await owner.BeginTransactionAsync();
                await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
                await using var expire=new NpgsqlCommand("UPDATE integration.direct_credential_test_limits SET started_at=clock_timestamp()-interval '2 minutes' WHERE tenant_id=$1",owner,tx);
                expire.Parameters.AddWithValue(tenant); await expire.ExecuteNonQueryAsync(); await tx.CommitAsync();
            }
            var beforeProbe=relay.DirectRequests;
            using (var unauthorizedProbe=await Call(HttpMethod.Post,"/credentials/outbound-api-key/test","\"v3\"",subject:"agent"))
                Assert.Equal(HttpStatusCode.Forbidden,unauthorizedProbe.StatusCode);
            Assert.Equal(beforeProbe,relay.DirectRequests); Assert.Equal(0,target.Requests);
            var stalePause=relay.PauseNextRead();
            var staleProbe=Call(HttpMethod.Post,"/credentials/outbound-api-key/test","\"v3\"");
            await stalePause.Started.WaitAsync(TimeSpan.FromSeconds(20));
            try
            {
                await using var owner=new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync(); await using var tx=await owner.BeginTransactionAsync();
                await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
                await using var change=new NpgsqlCommand("UPDATE integration.direct_connections SET version=version+1,base_url='https://unapproved.example' WHERE tenant_id=$1 AND id=$2",owner,tx);
                change.Parameters.AddWithValue(tenant); change.Parameters.AddWithValue(connection); await change.ExecuteNonQueryAsync(); await tx.CommitAsync();
            }
            finally { stalePause.Release(); }
            using (var staleResult=await staleProbe.WaitAsync(TimeSpan.FromSeconds(20)))
            {
                Assert.Equal(HttpStatusCode.OK,staleResult.StatusCode);
                using var staleBody=JsonDocument.Parse(await staleResult.Content.ReadAsStringAsync());
                Assert.Equal("unavailable",staleBody.RootElement.GetProperty("status").GetString());
            }
            Assert.Equal(0,target.Requests);
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync(); await using var tx=await owner.BeginTransactionAsync();
                await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
                await using var restoreConnection=new NpgsqlCommand("UPDATE integration.direct_connections SET version=3,base_url='https://demo.example.net/customer-input' WHERE tenant_id=$1 AND id=$2",owner,tx);
                restoreConnection.Parameters.AddWithValue(tenant); restoreConnection.Parameters.AddWithValue(connection); await restoreConnection.ExecuteNonQueryAsync(); await tx.CommitAsync();
            }
            using (var probe=await Call(HttpMethod.Post,"/credentials/outbound-api-key/test","\"v3\""))
            {
                Assert.Equal(HttpStatusCode.OK,probe.StatusCode);
                using var probeBody=JsonDocument.Parse(await probe.Content.ReadAsStringAsync());
                Assert.Equal("ready",probeBody.RootElement.GetProperty("status").GetString());
            }
            Assert.Equal("token-example",capturedKey); Assert.Equal(1,target.Requests);
            Assert.Equal("/manifest",capturedPath);
            var liveConfig=configured.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            var originalDatabase=liveConfig["ConnectionStrings:Platform"];
            try
            {
                liveConfig["ConnectionStrings:Platform"]=new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString) { Database="different_direct_snapshot" }.ConnectionString;
                using var snapshotProbe=await Call(HttpMethod.Post,"/credentials/outbound-api-key/test","\"v3\"");
                Assert.Equal(HttpStatusCode.OK,snapshotProbe.StatusCode);
                using var snapshotBody=JsonDocument.Parse(await snapshotProbe.Content.ReadAsStringAsync());
                Assert.Equal("ready",snapshotBody.RootElement.GetProperty("status").GetString());
            }
            finally { liveConfig["ConnectionStrings:Platform"]=originalDatabase; }
            Assert.Equal(2,target.Requests);
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync(); await using var tx=await owner.BeginTransactionAsync();
                await using (var set=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",owner,tx)) { set.Parameters.AddWithValue(tenant.ToString()); await set.ExecuteNonQueryAsync(); }
                await using var expire=new NpgsqlCommand("UPDATE integration.direct_credential_test_limits SET started_at=clock_timestamp()-interval '2 minutes' WHERE tenant_id=$1",owner,tx);
                expire.Parameters.AddWithValue(tenant); await expire.ExecuteNonQueryAsync(); await tx.CommitAsync();
            }
            Volatile.Write(ref interruptProbe,1);
            try
            {
                using var interrupted=await Call(HttpMethod.Post,"/credentials/outbound-api-key/test","\"v3\"");
                Assert.Equal(HttpStatusCode.OK,interrupted.StatusCode);
                Assert.Equal("no-store",interrupted.Headers.CacheControl?.ToString());
                var interruptedText=await interrupted.Content.ReadAsStringAsync();
                Assert.DoesNotContain("token-example",interruptedText);
                using var interruptedBody=JsonDocument.Parse(interruptedText);
                Assert.Equal("failed",interruptedBody.RootElement.GetProperty("status").GetString());
                Assert.Equal("DIRECT_PROBE_FAILED",interruptedBody.RootElement.GetProperty("reasonToken").GetString());
                Assert.NotEqual(Guid.Empty,interruptedBody.RootElement.GetProperty("correlationId").GetGuid());
            }
            finally { Volatile.Write(ref interruptProbe,0); }
            Assert.Equal(3,target.Requests);
            using (var generic=await Send(HttpMethod.Post,"/api/v1/integrations/connections","""{"name":"Generic","baseUrl":"https://unapproved.example"}""",scope:"integrations.install"))
            {
                Assert.Equal(HttpStatusCode.Created,generic.StatusCode);
                using var genericBody=JsonDocument.Parse(await generic.Content.ReadAsStringAsync());
                var genericId=genericBody.RootElement.GetProperty("id").GetGuid();
                using var request=new HttpRequestMessage(HttpMethod.Post,$"https://localhost/api/v1/integrations/connections/{genericId:D}/credentials/outbound-api-key/test");
                request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject="owner",Role="owner",Scope="integrations.install" }));
                request.Headers.Add("X-Tenant-Id",tenant.ToString()); request.Headers.Add("If-Match","\"v1\"");
                var providerBefore=relay.DirectRequests;
                using var unavailable=await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.OK,unavailable.StatusCode);
                using var unavailableBody=JsonDocument.Parse(await unavailable.Content.ReadAsStringAsync());
                Assert.Equal("unavailable",unavailableBody.RootElement.GetProperty("status").GetString());
                Assert.Equal(providerBefore,relay.DirectRequests); Assert.Equal(3,target.Requests);
                for (var attempt=0;attempt<5;attempt++)
                {
                    using var limitedRequest=new HttpRequestMessage(HttpMethod.Post,$"https://localhost/api/v1/integrations/connections/{genericId:D}/credentials/outbound-api-key/test");
                    limitedRequest.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject="owner",Role="owner",Scope="integrations.install" }));
                    limitedRequest.Headers.Add("X-Tenant-Id",tenant.ToString()); limitedRequest.Headers.Add("If-Match","\"v1\"");
                    using var limited=await client.SendAsync(limitedRequest);
                    Assert.Equal(attempt==4 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK,limited.StatusCode);
                }
                Assert.Equal(providerBefore,relay.DirectRequests); Assert.Equal(3,target.Requests);
            }
            var revocationPause=relay.PauseNextRead();
            var testingDuringRevocation=Call(HttpMethod.Post,"/credentials/inbound-hmac/test","\"v3\"");
            await revocationPause.Started.WaitAsync(TimeSpan.FromSeconds(20));
            HttpResponseMessage revoke;
            try { revoke=await Call(HttpMethod.Delete,"/credentials/inbound-hmac","\"v3\"",Guid.NewGuid().ToString()); }
            finally { revocationPause.Release(); }
            using (revoke) Assert.Equal(HttpStatusCode.Accepted,revoke.StatusCode);
            using (var staleReadiness=await testingDuringRevocation.WaitAsync(TimeSpan.FromSeconds(20)))
            {
                Assert.Equal(HttpStatusCode.OK,staleReadiness.StatusCode);
                using var staleBody=JsonDocument.Parse(await staleReadiness.Content.ReadAsStringAsync());
                Assert.Equal("unavailable",staleBody.RootElement.GetProperty("status").GetString());
            }
            Volatile.Write(ref pauseProbe,1);
            var runningProbe=Call(HttpMethod.Post,"/credentials/outbound-api-key/test","\"v4\"");
            await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var outboundRevoke=Call(HttpMethod.Delete,"/credentials/outbound-api-key","\"v4\"",Guid.NewGuid().ToString());
            var outboundRestore=ContainerImages.Docker("run","--rm","--network","none","--user","0:0","--mount",$"type=bind,source={fence.FullName},target=/fence","--entrypoint","/usr/bin/flock",ContainerImages.Pins["POSTGRES_IMAGE"],"-x","/fence/lock","/bin/sh","-c","touch /fence/outbound-held");
            try { await Task.Delay(700); Assert.False(outboundRevoke.IsCompleted); Assert.False(File.Exists(Path.Combine(fence.FullName,"outbound-held"))); }
            finally { releaseProbe.TrySetResult(); }
            using (var finishedProbe=await runningProbe.WaitAsync(TimeSpan.FromSeconds(20))) Assert.Equal(HttpStatusCode.OK,finishedProbe.StatusCode);
            using (var finishedRevoke=await outboundRevoke.WaitAsync(TimeSpan.FromSeconds(20))) Assert.Equal(HttpStatusCode.Accepted,finishedRevoke.StatusCode);
            await outboundRestore.WaitAsync(TimeSpan.FromSeconds(20));
            // A real published inbound credential can be activated, rotated while active,
            // disabled, then revoked without bypassing the restore/provider fence.
            var newSecret=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var newBody=JsonSerializer.Serialize(new { slot="inbound-hmac", value=newSecret });
            using (var savedAgain=await Call(HttpMethod.Put,"/credentials/inbound-hmac","\"v5\"",Guid.NewGuid().ToString(),newBody))
                Assert.Equal(HttpStatusCode.Accepted,savedAgain.StatusCode);
            var eventBody="{\"source\":\"lms\",\"type\":\"registered\",\"schemaVersion\":1,\"emailPointer\":\"/email\",\"dataSchema\":{\"type\":\"object\"}}";
            using (var catalog=await Call(HttpMethod.Put,"/event-catalog/1","\"v6\"",body:eventBody))
                Assert.Equal(HttpStatusCode.Created,catalog.StatusCode);
            using (var activated=await Call(HttpMethod.Post,"/activate","\"v7\""))
                Assert.Equal(HttpStatusCode.OK,activated.StatusCode);
            var rotatedSecret=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var rotatedBody=JsonSerializer.Serialize(new { slot="inbound-hmac", value=rotatedSecret });
            using (var rotated=await Call(HttpMethod.Put,"/credentials/inbound-hmac","\"v8\"",Guid.NewGuid().ToString(),rotatedBody))
                Assert.Equal(HttpStatusCode.Accepted,rotated.StatusCode);
            using (var disabled=await Call(HttpMethod.Post,"/disable","\"v9\""))
                Assert.Equal(HttpStatusCode.OK,disabled.StatusCode);
            using (var retired=await Call(HttpMethod.Delete,"/credentials/inbound-hmac","\"v10\"",Guid.NewGuid().ToString()))
                Assert.Equal(HttpStatusCode.Accepted,retired.StatusCode);
            using (var stopped=await Call(HttpMethod.Post,"/retire","\"v11\""))
                Assert.Equal(HttpStatusCode.OK,stopped.StatusCode);
            using (var deniedRetired=await Call(HttpMethod.Put,"/credentials/inbound-hmac","\"v12\"",Guid.NewGuid().ToString(),newBody))
                await Problem(deniedRetired,HttpStatusCode.Conflict,"DIRECT_CONNECTION_STATE_CONFLICT");
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();
                await using var grantColumn=new NpgsqlCommand($"GRANT UPDATE (status) ON integration.direct_credential_bindings TO {PostgresFixture.Quote(db.ApplicationRole)}",owner);
                await grantColumn.ExecuteNonQueryAsync();
            }
            var beforeColumn=relay.DirectRequests;
            using (var unsafeColumn=await Call(HttpMethod.Put,"/credentials/outbound-api-key","\"v4\"",Guid.NewGuid().ToString(),"{\"slot\":\"outbound-api-key\",\"value\":\"column-test\"}"))
                Assert.Equal(HttpStatusCode.ServiceUnavailable,unsafeColumn.StatusCode);
            Assert.Equal(beforeColumn,relay.DirectRequests);
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();
                await using var revokeColumn=new NpgsqlCommand($"REVOKE UPDATE (status) ON integration.direct_credential_bindings FROM {PostgresFixture.Quote(db.ApplicationRole)}",owner);
                await revokeColumn.ExecuteNonQueryAsync();
            }
            await using (var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();
                await using var grant=new NpgsqlCommand($"GRANT EXECUTE ON FUNCTION platform.publish_direct_credential(uuid,uuid,uuid,text,text,uuid,text) TO {PostgresFixture.Quote(db.ApplicationRole)}",owner);
                await grant.ExecuteNonQueryAsync();
            }
            var beforeUnsafe=relay.DirectRequests;
            using var unsafeRole=await Call(HttpMethod.Put,"/credentials/outbound-api-key","\"v4\"",Guid.NewGuid().ToString(),"{\"slot\":\"outbound-api-key\",\"value\":\"new-token\"}");
            Assert.Equal(HttpStatusCode.ServiceUnavailable,unsafeRole.StatusCode); Assert.Equal(beforeUnsafe,relay.DirectRequests);
            }
        }
        finally
        {
            await Root("rm -f /fence/grant /fence/lock /fence/held /fence/release /fence/test-held /fence/outbound-held && chown \"$1:$2\" /fence",ContainerImages.RuntimeUid,ContainerImages.RuntimeGid);
            fence.Delete(); files.Delete(true);
        }
    }
}
