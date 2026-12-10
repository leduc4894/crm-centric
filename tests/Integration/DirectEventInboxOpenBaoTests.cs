using System.Net.Http.Json;
using System.Diagnostics;
using System.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Platform.Api.Integrations;
using Platform.Api.Operations;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class DirectEventInboxOpenBaoTests : IAsyncLifetime
{
    private static void Diagnostic(string phase)
    {
        var path=Environment.GetEnvironmentVariable("DIRECT_EVENT_TEST_PROGRESS_FILE");
        if(!string.IsNullOrEmpty(path))File.WriteAllText(path,phase);
    }
    private readonly OpenBaoFixture bao=new();private readonly PostgresFixture db=new(durableCommits:true);
    private HttpClient admin=null!;private OpenBaoIdentity dedupIdentity=null!,encryptIdentity=null!,decryptIdentity=null!;
    private string? secretsDirectory;
    private readonly byte[] key=Enumerable.Repeat((byte)41,32).ToArray();
    public async Task InitializeAsync()
    {
        await db.InitializeAsync();await bao.StartAsync();await bao.InitializeAsync();await bao.UnsealAsync();admin=bao.CreateOperatorClient();
        await Configure("sys/mounts/secret",new{type="kv",options=new{version="2"}});
        await Configure("secret/data/platform/direct-inbox-dedup/v1",new{data=new{value=Convert.ToBase64String(key)},options=new{cas=0}});
        await Configure("sys/mounts/inbox-transit",new{type="transit"});await Configure("inbox-transit/keys/inbox",new{type="aes256-gcm96"});await Configure("sys/auth/approle",new{type="approle"});
        dedupIdentity=await Identity("inbox-dedup","secret/data/platform/direct-inbox-dedup/v1","read");
        encryptIdentity=await Identity("inbox-encrypt","inbox-transit/encrypt/inbox","update");
        decryptIdentity=await Identity("inbox-decrypt","inbox-transit/decrypt/inbox","update");
    }
    private async Task Configure(string path,object body){using var r=await admin.PostAsJsonAsync("v1/"+path,body);r.EnsureSuccessStatusCode();}
    private async Task<OpenBaoIdentity> Identity(string role,string path,string capability)
    {
        await Configure("sys/policies/acl/"+role,new{policy=$"path \"{path}\" {{ capabilities = [\"{capability}\"] }}"});
        await Configure("auth/approle/role/"+role,new{token_policies=role,token_ttl=900,token_max_ttl=3600,secret_id_num_uses=1,secret_id_ttl=300});
        var roleId=await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/"+role+"/role-id");using var request=new HttpRequestMessage(HttpMethod.Post,"v1/auth/approle/role/"+role+"/secret-id");request.Headers.Add("X-Vault-Wrap-TTL","5m");using var response=await admin.SendAsync(request);response.EnsureSuccessStatusCode();var wrap=await response.Content.ReadFromJsonAsync<JsonElement>();
        return new OpenBaoIdentity(bao.Address,bao.Authority,role,roleId.GetProperty("data").GetProperty("role_id").GetString()!,wrap.GetProperty("wrap_info").GetProperty("token").GetString()!);
    }
    public async Task DisposeAsync(){dedupIdentity?.Dispose();encryptIdentity?.Dispose();decryptIdentity?.Dispose();admin?.Dispose();await bao.DisposeAsync();await db.DisposeAsync();if(secretsDirectory is not null && Directory.Exists(secretsDirectory))Directory.Delete(secretsDirectory,true);}
    [Theory]
    [InlineData("normal")]
    [InlineData("startup_outage")]
    [InlineData("stop_during_retry")]
    [InlineData("role_changed_during_retry")]
    [InlineData("broad")]
    [InlineData("specific")]
    [InlineData("policy_change")]
    [InlineData("refresh")]
    [InlineData("test_only_concurrency")]
    public async Task Ingress_login_and_real_openbao_persist_only_bound_ciphertext_and_fail_closed_on_outage(string scenario)
    {
        if(scenario=="test_only_concurrency" && Environment.GetEnvironmentVariable("DIRECT_EVENT_CONCURRENCY_CHILD")!="1")
        {
            // Isolate outstanding TestServer requests and fixture teardown behind a hard process deadline.
            var progress=Path.Combine(Path.GetTempPath(),"direct-inbox-progress-"+Guid.NewGuid().ToString("N"));
            try
            {
                var runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
                var root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
                if (string.IsNullOrWhiteSpace(root))
                    root = Directory.GetParent(runtime.TrimEnd(Path.DirectorySeparatorChar))?.Parent?.Parent?.FullName;
                Assert.False(string.IsNullOrWhiteSpace(root), "DOTNET_TEST_HOST_UNAVAILABLE");
                var host = Path.Combine(root!, "dotnet");
                var vstest = Path.Combine(root!, "sdk", "10.0.403", "vstest.console.dll");
                Assert.True(File.Exists(host) && File.Exists(vstest), "DOTNET_TEST_HOST_UNAVAILABLE");
                var start=new ProcessStartInfo(host);
                start.ArgumentList.Add(vstest);
                start.ArgumentList.Add(typeof(DirectEventInboxOpenBaoTests).Assembly.Location);
                start.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName~DirectEventInboxOpenBaoTests&DisplayName~test_only_concurrency");
                start.Environment["DIRECT_EVENT_CONCURRENCY_CHILD"]="1";
                start.Environment["DIRECT_EVENT_TEST_PROGRESS_FILE"]=progress;
                var child=await BoundedTestProcess.RunAsync(start,TimeSpan.FromSeconds(85));
                var phase=File.Exists(progress)?await File.ReadAllTextAsync(progress):"no phase reported";
                Assert.False(child.TimedOut,$"100-request child exceeded hard deadline and was killed: {phase}");
                Assert.NotEqual("no phase reported",phase);
                Assert.True(child.ExitCode==0,$"100-request child failed with exit code {child.ExitCode}: {phase}");
            }
            finally { if(File.Exists(progress))File.Delete(progress); }
            return;
        }
        Diagnostic("setup-start");
        var tenant=Guid.NewGuid();var connection=Guid.NewGuid();var operation=Guid.NewGuid();var workflow=Guid.NewGuid();
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();await using(var ctx=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options))await ctx.Database.MigrateAsync();
            await DatabaseRoleGrants.ApplyAsync(owner,db.ApplicationRole,default);
            await using(var tenantInsert=new NpgsqlCommand("INSERT INTO platform.tenants VALUES($1,'A','active',now())",owner)){tenantInsert.Parameters.AddWithValue(tenant);await tenantInsert.ExecuteNonQueryAsync();}
            await using(var keyInsert=new NpgsqlCommand("INSERT INTO integration.direct_inbox_dedup_authority(singleton,key_version,fingerprint) VALUES(true,1,$1)",owner)){keyInsert.Parameters.AddWithValue(DirectInboxDedupKey.Fingerprint(key));await keyInsert.ExecuteNonQueryAsync();}
            await using var tx=await owner.BeginTransactionAsync();await SetTenant(owner,tx,tenant);
            foreach(var sql in new[]{"INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'test','https://example.test','active')", "INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,gen_random_uuid(),'test','test','inbound-hmac',decode(repeat('00',32),'hex'),1,'published')", "INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,'synthetic','active')", "INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema) VALUES($1,$2,1,'urn:test','test','/email','{\"type\":\"object\",\"required\":[\"email\"]}'::jsonb)", "INSERT INTO integration.direct_event_subscriptions(tenant_id,connection_id,schema_version,workflow_id,workflow_version) VALUES($1,$2,1,$4,1)"})
            {await using var cmd=new NpgsqlCommand(sql,owner,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);if(sql.Contains("$3"))cmd.Parameters.AddWithValue(operation);if(sql.Contains("$4")){cmd.Parameters.AddWithValue(operation);cmd.Parameters.AddWithValue(workflow);}await cmd.ExecuteNonQueryAsync();}await tx.CommitAsync();
        }
        Diagnostic("seeded-database");
        var login="ingress_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");
        await using(var root=new NpgsqlConnection(db.AdminConnectionString)){await root.OpenAsync();await PostgresFixture.ExecuteAsync(root,$"CREATE ROLE crm_direct_inbox_ingress NOLOGIN; CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT crm_direct_inbox_ingress TO {PostgresFixture.Quote(login)}; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString)){await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,"GRANT USAGE ON SCHEMA platform TO crm_direct_inbox_ingress; GRANT EXECUTE ON FUNCTION platform.ingress_direct_inbox_probe(uuid,uuid,uuid,bigint,bytea,bytea,integer), platform.ingress_direct_inbox_admit(uuid,uuid,uuid,bigint,uuid,bytea,bytea,integer,text) TO crm_direct_inbox_ingress");}
        await using var ingress=NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString);await using var app=NpgsqlDataSource.Create(db.ApplicationConnectionString);
        var guard=new DirectInboxDedupGuard(app,new DirectInboxDedupOpenBao(dedupIdentity).ReadAsync);var transit=new DirectInboxTransit(encryptIdentity,decryptIdentity);var store=new DirectEventInboxStore(ingress,guard,transit.EncryptAsync);
        var body=Encoding.UTF8.GetBytes("{\"specversion\":\"1.0\",\"id\":\"e-1\",\"source\":\"urn:test\",\"type\":\"test\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{\"email\":\"person@example.test\"}}");
        var verified=new DirectVerificationResult(true,200,"OK",Guid.NewGuid(),tenant,connection,operation,1,body,"e-1",1);
        Diagnostic("before-initial-store");
        var result=await store.AdmitAsync(verified,default);Assert.Equal(202,result.StatusCode);Assert.Equal("accepted",result.Status);Assert.NotNull(result.InboxId);
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await SetTenant(owner,tx,tenant);await using var read=new NpgsqlCommand("SELECT ciphertext FROM integration.direct_event_inbox WHERE (tenant_id,id)=($1,$2)",owner,tx);read.Parameters.AddWithValue(tenant);read.Parameters.AddWithValue(result.InboxId!.Value);var ciphertext=Assert.IsType<string>(await read.ExecuteScalarAsync());Assert.DoesNotContain("person",ciphertext);var decrypted=await transit.DecryptAsync(tenant,connection,result.InboxId.Value,ciphertext,default);Assert.True(decrypted.Success);Assert.Equal(body,decrypted.Plaintext);
        }
        var duplicate=await store.AdmitAsync(verified,default);Assert.Equal(202,duplicate.StatusCode);Assert.Equal("duplicate",duplicate.Status);Assert.Equal(result.InboxId,duplicate.InboxId);
        Diagnostic("initial-store-done");
        var hmac=Enumerable.Repeat((byte)42,32).ToArray();var path=$"secret/data/direct/{tenant:D}/{connection:D}/inbound-hmac/{operation:D}";
        await Configure(path,new{data=new{operation_id=operation,value=Convert.ToBase64String(hmac)},options=new{cas=0}});
        if(scenario=="test_only_concurrency")
        {
            // Explicit test-only capability injection: production host remains inert.
            Diagnostic("before-binding-identity");
            using var inbound=await Identity("test-only-binding",path,"read");Diagnostic("binding-identity-ready");
            // Independent pools share a bounded PostgreSQL server; leave reserve slots.
            await using var boundedApp=NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString){MaxPoolSize=24}.ConnectionString);
            await using var boundedIngress=NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString){MaxPoolSize=24}.ConnectionString);
            DirectInboxPhaseTrace.Reset();
            var innerBinding=new DirectEventPostgresBindingResolver(boundedApp,(t,c)=>new OpenBaoDirectSecretStore(inbound,t,c,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance));
            var binding=new TrackingBinding(innerBinding);
            var limiter=new DirectEventRateLimiter(300,TimeSpan.FromMinutes(1));var verifier=new DirectEventVerifier(binding,limiter);
            var started=0;var verifyDone=0;var verifiedCount=0;var storeDone=0;var completed=0;var dedupOk=0;var dedupFail=0;var encryptOk=0;var encryptFail=0;var storeUnavailable=0;
            var trackedGuard=new DirectInboxDedupGuard(boundedApp,async ct=>{var read=await new DirectInboxDedupOpenBao(dedupIdentity).ReadAsync(ct);if(read is null)Interlocked.Increment(ref dedupFail);else Interlocked.Increment(ref dedupOk);return read;});
            var trackedStore=new DirectEventInboxStore(boundedIngress,trackedGuard,async(t,c,i,b,ct)=>{var encrypted=await transit.EncryptAsync(t,c,i,b,ct);if(encrypted.Success)Interlocked.Increment(ref encryptOk);else Interlocked.Increment(ref encryptFail);return encrypted;});
            var runtime=new DirectEventIngressRuntime(limiter,128,TimeSpan.FromSeconds(10),async(request,ct)=>
            {
                Interlocked.Increment(ref started);var v=await verifier.VerifyAfterRateLimitAsync(request,ct);
                Interlocked.Increment(ref verifyDone);if(v.Success)Interlocked.Increment(ref verifiedCount);
                var answer=v.Success?await trackedStore.AdmitAsync(v,ct):new DirectEventAdmissionResult(v.StatusCode,v.Reason,v.CorrelationId);
                if(v.Success){Interlocked.Increment(ref storeDone);if(answer.StatusCode==503)Interlocked.Increment(ref storeUnavailable);}
                Interlocked.Increment(ref completed);return answer;
            });
            using var webTest=new ApiFactory(new Dictionary<string,string?>{["ConnectionStrings:Platform"]=db.ApplicationConnectionString,["DirectEvents:Enabled"]="true"},services=>{services.AddSingleton(runtime);services.AddSingleton<IStartupFilter,TestRawTarget>();});
            Diagnostic("before-testserver");
            using var http=webTest.CreateClient(new(){BaseAddress=new Uri("https://localhost")});using var cutoff=new CancellationTokenSource(TimeSpan.FromSeconds(45));
            Diagnostic("testserver-ready");
            var monitor=Task.Run(async()=>{try{while(true){await Task.Delay(TimeSpan.FromSeconds(5),cutoff.Token);Diagnostic($"started={started};bindStarted={binding.Started};bindDone={binding.Done};verifyDone={verifyDone};verified={verifiedCount};storeDone={storeDone};completed={completed};dedupOk={dedupOk};dedupFail={dedupFail};encryptOk={encryptOk};encryptFail={encryptFail};storeUnavailable={storeUnavailable};active={runtime.ActiveCount};phases={DirectInboxPhaseTrace.Snapshot()}");}}catch(OperationCanceledException) when(cutoff.IsCancellationRequested){}});
            var floodBody=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(body).Replace("e-1","e-4"));
            async Task<(Guid,string)> SendOne()
            {
                using var reply=await SendSigned(http,tenant,connection,"synthetic","e-4",floodBody,hmac,cutoff.Token);
                using var json=JsonDocument.Parse(await reply.Content.ReadAsStringAsync(cutoff.Token));
                if(reply.StatusCode!=HttpStatusCode.Accepted)return(Guid.Empty,$"ERROR:{(int)reply.StatusCode}:{json.RootElement.GetProperty("reasonToken").GetString()}");
                return(json.RootElement.GetProperty("inboxId").GetGuid(),json.RootElement.GetProperty("status").GetString()!);
            }
            (Guid,string)[] receipts;
            try{receipts=await Task.WhenAll(Enumerable.Range(0,100).Select(_=>SendOne())).WaitAsync(cutoff.Token);}
            catch(OperationCanceledException) when(cutoff.IsCancellationRequested)
            {Diagnostic($"timeout:started={started};bindStarted={binding.Started};bindDone={binding.Done};verifyDone={verifyDone};verified={verifiedCount};storeDone={storeDone};completed={completed};dedupOk={dedupOk};dedupFail={dedupFail};encryptOk={encryptOk};encryptFail={encryptFail};storeUnavailable={storeUnavailable};active={runtime.ActiveCount};phases={DirectInboxPhaseTrace.Snapshot()}");throw new Xunit.Sdk.XunitException($"Bounded test timed out: started={started}, bindStarted={binding.Started}, bindDone={binding.Done}, verifyDone={verifyDone}, verified={verifiedCount}, storeDone={storeDone}, completed={completed}, dedupOk={dedupOk}, dedupFail={dedupFail}, encryptOk={encryptOk}, encryptFail={encryptFail}, storeUnavailable={storeUnavailable}.");}
            finally{cutoff.Cancel();await monitor;}
            var failures=receipts.Where(x=>x.Item2.StartsWith("ERROR:",StringComparison.Ordinal)).GroupBy(x=>x.Item2).Select(g=>$"{g.Key}={g.Count()}").ToArray();
            Diagnostic($"outcomes={string.Join(',',failures)};started={started};verified={verifiedCount};completed={completed};storeUnavailable={storeUnavailable}");
            Assert.True(failures.Length==0,$"Outcomes {string.Join(',',failures)}; started={started},verified={verifiedCount},completed={completed},dedupOk={dedupOk},dedupFail={dedupFail},encryptOk={encryptOk},encryptFail={encryptFail},storeUnavailable={storeUnavailable}");
            Assert.Single(receipts,x=>x.Item2=="accepted");Assert.Equal(99,receipts.Count(x=>x.Item2=="duplicate"));Assert.Single(receipts.Select(x=>x.Item1).Distinct());
            await using var verifyConnection=new NpgsqlConnection(db.MigrationConnectionString);await verifyConnection.OpenAsync();await using var verifyTx=await verifyConnection.BeginTransactionAsync();await SetTenant(verifyConnection,verifyTx,tenant);
            await using var count=new NpgsqlCommand("SELECT count(*) FROM integration.direct_event_work WHERE (tenant_id,inbox_id)=($1,$2)",verifyConnection,verifyTx);count.Parameters.AddWithValue(tenant);count.Parameters.AddWithValue(receipts[0].Item1);Assert.Equal(1L,await count.ExecuteScalarAsync());return;
        }
        secretsDirectory=Path.Combine(Path.GetTempPath(),"direct-ingress-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(secretsDirectory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        var settings=new Dictionary<string,string?>{
            ["ConnectionStrings:Platform"]=db.ApplicationConnectionString,["DirectEvents:Enabled"]="true",["DirectEvents:RateLimit:Requests"]="200",["DirectEvents:RateLimit:WindowSeconds"]="60",
            ["DirectEvents:MaxConcurrentRequests"]="24",["DirectEvents:BodyTimeoutMilliseconds"]="10000",["DirectEvents:Ingress:BaoOrigin"]=bao.Address.AbsoluteUri,
            ["DirectEvents:Ingress:DatabaseFile"]=WriteProtected("database",new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString),
            ["DirectEvents:Ingress:AuthorityFile"]=WriteProtected("authority",bao.Authority.ExportCertificatePem())};
        var specificOutbound=$"secret/data/direct/{tenant:D}/{connection:D}/outbound-api-key/{operation:D}";
        var extra=scenario=="specific"?$" path \"{specificOutbound}\" {{ capabilities = [\"read\"] }}":"";
        await HostIdentity(settings,"Binding","runtime-binding",scenario=="broad"?"secret/data/direct/*":"secret/data/direct/+/+/inbound-hmac/*","read",extra);
        await HostIdentity(settings,"Dedup","runtime-dedup","secret/data/platform/direct-inbox-dedup/v1","read");
        await HostIdentity(settings,"Encrypt","runtime-encrypt","inbox-transit/encrypt/inbox","update");
        if(scenario is "startup_outage" or "stop_during_retry" or "role_changed_during_retry") await bao.SealAsync();
        using var web=new ApiFactory(settings,services=>services.AddSingleton<IStartupFilter,TestRawTarget>());
        using var client=web.CreateClient(new(){BaseAddress=new Uri("https://localhost")});
        var httpBody=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(body).Replace("e-1","e-2"));
        if(scenario=="role_changed_during_retry")
        {
            using(var before=await SendSigned(client,tenant,connection,"synthetic","e-2",httpBody,hmac))
                Assert.Equal(HttpStatusCode.ServiceUnavailable,before.StatusCode);
            await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"GRANT SELECT ON integration.direct_event_inbox TO {PostgresFixture.Quote(db.ApplicationRole)}");}
            await bao.UnsealAsync();await Task.Delay(TimeSpan.FromSeconds(5));
            using var after=await SendSigned(client,tenant,connection,"synthetic","e-2",httpBody,hmac);
            Assert.Equal(HttpStatusCode.ServiceUnavailable,after.StatusCode);
            return;
        }
        if(scenario=="stop_during_retry")
        {
            using(var before=await SendSigned(client,tenant,connection,"synthetic","e-2",httpBody,hmac))
                Assert.Equal(HttpStatusCode.ServiceUnavailable,before.StatusCode);
            var host=web.Services.GetRequiredService<DirectEventIngressHost>();
            await Task.WhenAll(host.StopAsync(default),host.StopAsync(default),host.DisposeAsync().AsTask());
            await bao.UnsealAsync();await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.Null(host.Runtime);
            using var after=await SendSigned(client,tenant,connection,"synthetic","e-2",httpBody,hmac);
            Assert.Equal(HttpStatusCode.ServiceUnavailable,after.StatusCode);
            return;
        }
        if(scenario=="startup_outage")
        {
            using(var before=await SendSigned(client,tenant,connection,"synthetic","e-2",httpBody,hmac))
                Assert.Equal(HttpStatusCode.ServiceUnavailable,before.StatusCode);
            await bao.UnsealAsync();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while(!timeout.IsCancellationRequested)
            {
                using var attempt=await SendSigned(client,tenant,connection,"synthetic","e-2",httpBody,hmac,timeout.Token);
                if(attempt.StatusCode==HttpStatusCode.Accepted)
                {
                    var receipt=await attempt.Content.ReadFromJsonAsync<JsonElement>(timeout.Token);
                    Assert.Equal("accepted",receipt.GetProperty("status").GetString());
                    return;
                }
                await Task.Delay(250,timeout.Token);
            }
            Assert.Fail("Host did not recover after OpenBao unseal");
        }
        // Operator-managed OpenBao policies are an explicit MVP deployment boundary.
        // A properly configured host admits signed events; provider outage fails closed.
        using(var initial=await SendSigned(client,tenant,connection,"synthetic","e-2",httpBody,hmac))
        {
            Assert.Equal(HttpStatusCode.Accepted,initial.StatusCode);
            var receipt=await initial.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("accepted",receipt.GetProperty("status").GetString());
        }
        if (scenario == "normal")
        {
            var sdkBody=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(body).Replace("e-1","sdk-event"));
            Guid sdkInbox;
            using(var sdkRequest=Crm.Client.DirectEventSignedRequest.Create(new Uri("https://localhost"),connection,"synthetic","sdk-event",1,DateTimeOffset.UtcNow,hmac,sdkBody))
            using(var sdkResponse=await client.SendAsync(sdkRequest))
            {
                Assert.Equal(HttpStatusCode.Accepted,sdkResponse.StatusCode);
                var receipt=await sdkResponse.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("accepted",receipt.GetProperty("status").GetString());sdkInbox=receipt.GetProperty("inboxId").GetGuid();
            }
            using(var sdkRetry=Crm.Client.DirectEventSignedRequest.Create(new Uri("https://localhost"),connection,"synthetic","sdk-event",1,DateTimeOffset.UtcNow,hmac,sdkBody))
            using(var sdkResponse=await client.SendAsync(sdkRetry))
            {
                Assert.Equal(HttpStatusCode.Accepted,sdkResponse.StatusCode);
                var receipt=await sdkResponse.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("duplicate",receipt.GetProperty("status").GetString());Assert.Equal(sdkInbox,receipt.GetProperty("inboxId").GetGuid());
            }
            // Exercise the signed wire consumer, not only the parser: both
            // representations refer to the real 1990-12-31 leap second.
            foreach (var (eventId, eventTime, expected) in new[]
            {
                ("leap-utc", "1990-12-31T23:59:60Z", HttpStatusCode.Accepted),
                ("leap-offset", "1990-12-31T15:59:60-08:00", HttpStatusCode.Accepted),
                ("leap-invalid", "1990-12-30T23:59:60Z", HttpStatusCode.BadRequest)
            })
            {
                var leapBody=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(body).Replace("e-1",eventId).Replace("2026-12-01T12:00:00Z",eventTime));
                using var leap=await SendSigned(client,tenant,connection,"synthetic",eventId,leapBody,hmac);
                Assert.Equal(expected,leap.StatusCode);
            }
            var productionRuntime=web.Services.GetRequiredService<DirectEventIngressHost>().Runtime;
            Assert.NotNull(productionRuntime);
            await PackagedSdkConsumerUsesRealKestrel(productionRuntime!,connection,hmac);
        }
        if(scenario is "policy_change" or "refresh")
        {
            await Configure("sys/policies/acl/runtime-binding",new{policy=$"path \"secret/data/direct/+/+/inbound-hmac/*\" {{ capabilities = [\"read\"] }} path \"{specificOutbound}\" {{ capabilities = [\"read\"] }}"});
            if(scenario=="refresh")
            {
                using var renew=new HttpRequestMessage(HttpMethod.Post,"v1/auth/approle/role/runtime-binding/secret-id");renew.Headers.Add("X-Vault-Wrap-TTL","5m");using var wrappedResponse=await admin.SendAsync(renew);wrappedResponse.EnsureSuccessStatusCode();var wrapped=await wrappedResponse.Content.ReadFromJsonAsync<JsonElement>();
                var replacement=WriteProtected("replacement-wrapper",wrapped.GetProperty("wrap_info").GetProperty("token").GetString()!);File.Move(replacement,settings["DirectEvents:Ingress:BindingWrapperFile"]!,true);
            }
            using var next=await SendSigned(client,tenant,connection,"synthetic","e-2",httpBody,hmac);
            Assert.Equal(HttpStatusCode.Accepted,next.StatusCode);
        }
        await bao.SealAsync();
        var outageBody=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(body).Replace("e-1","e-3"));
        using var outage=await SendSigned(client,tenant,connection,"synthetic","e-3",outageBody,hmac);
        Assert.Equal(HttpStatusCode.ServiceUnavailable,outage.StatusCode);
        if (scenario == "normal")
        {
            await bao.UnsealAsync();
            using var recovered=await SendSigned(client,tenant,connection,"synthetic","e-3",outageBody,hmac);
            Assert.Equal(HttpStatusCode.Accepted,recovered.StatusCode);
            var host=web.Services.GetRequiredService<DirectEventIngressHost>();
            await Task.WhenAll(host.StopAsync(default),host.StopAsync(default),host.DisposeAsync().AsTask());
            Assert.Null(host.Runtime);
            using var stopped=await SendSigned(client,tenant,connection,"synthetic","e-4",outageBody,hmac);
            Assert.Equal(HttpStatusCode.ServiceUnavailable,stopped.StatusCode);
        }
    }

    private static async Task PackagedSdkConsumerUsesRealKestrel(DirectEventIngressRuntime runtime,Guid connection,byte[] hmac)
    {
        using var rsa=RSA.Create(2048);
        var certificateRequest=new CertificateRequest("CN=localhost",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var alternateNames=new SubjectAlternativeNameBuilder();alternateNames.AddIpAddress(IPAddress.Loopback);alternateNames.AddDnsName("localhost");
        certificateRequest.CertificateExtensions.Add(alternateNames.Build());
        certificateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        using var certificate=certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(10));
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Testing"});
        builder.Logging.ClearProviders();builder.Configuration["DirectEvents:Enabled"]="true";
        builder.Services.AddSingleton(runtime);
        builder.WebHost.ConfigureKestrel(options=>options.Listen(IPAddress.Loopback,0,listen=>listen.UseHttps(certificate)));
        await using var app=builder.Build();app.UseOperationalErrors();app.MapDirectEventIngressEndpoints();await app.StartAsync();
        var caFile=Path.Combine(Path.GetTempPath(),"direct-sdk-ca-"+Guid.NewGuid().ToString("N")+".pem");
        await File.WriteAllTextAsync(caFile,certificate.ExportCertificatePem());
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var configuration=new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var consumer=Environment.GetEnvironmentVariable("DIRECT_EVENT_SDK_CONSUMER") ??
                Path.Combine(ContainerImages.Root,"tests/ClientConsumers/dotnet-direct-event/bin",configuration,"net10.0","Consumer.dll");
            Assert.True(File.Exists(consumer),"The separate generated-SDK consumer was not built.");
            var start=new ProcessStartInfo("dotnet") { RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
            start.ArgumentList.Add(consumer);start.ArgumentList.Add(address);start.ArgumentList.Add(connection.ToString("D"));
            start.Environment["SSL_CERT_FILE"]=caFile;
            using var process=Process.Start(start)!;
            await process.StandardInput.WriteLineAsync(Convert.ToBase64String(hmac));process.StandardInput.Close();
            var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45)); }
            catch (TimeoutException) { process.Kill(entireProcessTree:true);await process.WaitForExitAsync();throw; }
            Assert.Equal(0,process.ExitCode);Assert.Equal("DIRECT_SENDER_OK",(await output).Trim());Assert.Equal("",await error);
        }
        finally { await app.StopAsync();File.Delete(caFile); }
    }
    [Fact]
    public async Task Trigger_processor_decrypts_real_transit_only_for_lease_and_preserves_work_when_sealed()
    {
        var tenantId=Guid.NewGuid();var connection=Guid.NewGuid();var inbox=Guid.NewGuid();var flow1=Guid.NewGuid();var flow2=Guid.NewGuid();
        var body=Encoding.UTF8.GetBytes("synthetic-trigger-body");var transit=new DirectInboxTransit(encryptIdentity,decryptIdentity);
        var encrypted=await transit.EncryptAsync(tenantId,connection,inbox,body,default);Assert.True(encrypted.Success);
        await using var owner=new NpgsqlConnection(db.MigrationConnectionString);await owner.OpenAsync();
        await using(var context=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options)) await context.Database.MigrateAsync();
        await using(var create=new NpgsqlCommand("INSERT INTO platform.tenants VALUES($1,'A','active',now())",owner)){create.Parameters.AddWithValue(tenantId);await create.ExecuteNonQueryAsync();}
        await using(var create=new NpgsqlCommand("CREATE TABLE integration.test_trigger_receipt(tenant_id uuid NOT NULL,inbox_id uuid NOT NULL,workflow_id uuid NOT NULL,version integer NOT NULL,PRIMARY KEY(tenant_id,inbox_id,workflow_id,version))",owner))await create.ExecuteNonQueryAsync();
        await using(var tx=await owner.BeginTransactionAsync())
        {
            await SetTenant(owner,tx,tenantId);
            foreach(var (sql,values) in new (string,object[])[]{
                ("INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'synthetic','https://example.test','active')",new object[]{tenantId,connection}),
                ("INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$5,1,$6,1)",new object[]{tenantId,inbox,connection,new byte[32],new byte[32],encrypted.Ciphertext!}),
                ("INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1),($1,$2,$4,1)",new object[]{tenantId,inbox,flow1,flow2})})
            {await using var cmd=new NpgsqlCommand(sql,owner,tx);foreach(var value in values)cmd.Parameters.AddWithValue(value);await cmd.ExecuteNonQueryAsync();}await tx.CommitAsync();
        }
        await using var data=NpgsqlDataSource.Create(db.MigrationConnectionString);var adapter=new StoredTriggerAdapter(data,body);var dispatch=new DirectEventDispatch(data);
        var processor=new DirectEventTriggerProcessor(dispatch,transit.DecryptAsync,adapter);
        var first=await processor.ProcessAsync(tenantId,"worker",TimeSpan.FromSeconds(30),default);Assert.True(first.Success);Assert.Equal(1,adapter.Calls);
        await bao.SealAsync();var outage=await processor.ProcessAsync(tenantId,"worker",TimeSpan.FromSeconds(30),default);
        Assert.False(outage.Success);Assert.Equal("TRIGGER_PAYLOAD_UNAVAILABLE",outage.Reason);Assert.NotEqual(Guid.Empty,outage.CorrelationId);Assert.Equal(1,adapter.Calls);
        await using(var tx=await owner.BeginTransactionAsync())
        {
            await SetTenant(owner,tx,tenantId);await using var query=new NpgsqlCommand("SELECT count(*) FILTER(WHERE state='completed'),count(*) FILTER(WHERE state='leased') FROM integration.direct_event_work WHERE tenant_id=$1 AND inbox_id=$2",owner,tx);
            query.Parameters.AddWithValue(tenantId);query.Parameters.AddWithValue(inbox);await using var reader=await query.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal(1L,reader.GetInt64(0));Assert.Equal(1L,reader.GetInt64(1));
        }
    }
    private sealed class StoredTriggerAdapter(NpgsqlDataSource source,byte[] expected):IDirectEventTriggerAdapter
    {
        public int Calls {get;private set;}
        public async Task<TriggerReceipt?> AdmitAsync(Guid tenantId,Guid inboxId,Guid workflowId,int version,byte[] payload,CancellationToken ct)
        {
            Assert.Equal(expected,payload);Calls++;await using var c=await source.OpenConnectionAsync(ct);
            await using var cmd=new NpgsqlCommand("INSERT INTO integration.test_trigger_receipt(tenant_id,inbox_id,workflow_id,version) VALUES($1,$2,$3,$4) ON CONFLICT DO NOTHING",c);
            foreach(var value in new object[]{tenantId,inboxId,workflowId,version})cmd.Parameters.AddWithValue(value);await cmd.ExecuteNonQueryAsync(ct);
            return new(tenantId,inboxId,workflowId,version);
        }
    }
    private sealed class TrackingBinding(IDirectEventBindingResolver inner):IDirectEventBindingResolver
    {
        private int started,done;
        internal int Started=>Volatile.Read(ref started);internal int Done=>Volatile.Read(ref done);
        public async Task<DirectBindingResult> ResolveAsync(Guid connection,string keyId,CancellationToken ct)
        {Interlocked.Increment(ref started);try{return await inner.ResolveAsync(connection,keyId,ct);}finally{Interlocked.Increment(ref done);}}
    }
    private string WriteProtected(string name,string contents)
    {
        var path=Path.Combine(secretsDirectory!,name);using var stream=new FileStream(path,new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write,UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite});using var writer=new StreamWriter(stream);writer.Write(contents);return path;
    }
    private async Task HostIdentity(Dictionary<string,string?> settings,string prefix,string role,string path,string capability,string extra="")
    {
        await Configure("sys/policies/acl/"+role,new{policy=$"path \"{path}\" {{ capabilities = [\"{capability}\"] }} {extra}"});
        await Configure("auth/approle/role/"+role,new{token_policies=role,token_ttl=900,token_max_ttl=3600,secret_id_num_uses=1,secret_id_ttl=300});
        var roleId=await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/"+role+"/role-id");using var request=new HttpRequestMessage(HttpMethod.Post,"v1/auth/approle/role/"+role+"/secret-id");request.Headers.Add("X-Vault-Wrap-TTL","5m");using var response=await admin.SendAsync(request);response.EnsureSuccessStatusCode();var wrap=await response.Content.ReadFromJsonAsync<JsonElement>();
        settings["DirectEvents:Ingress:"+prefix+"Role"]=role;
        settings["DirectEvents:Ingress:"+prefix+"RoleIdFile"]=WriteProtected(prefix+"-role-id",roleId.GetProperty("data").GetProperty("role_id").GetString()!);
        settings["DirectEvents:Ingress:"+prefix+"WrapperFile"]=WriteProtected(prefix+"-wrapper",wrap.GetProperty("wrap_info").GetProperty("token").GetString()!);
    }
    private static async Task<HttpResponseMessage> SendSigned(HttpClient client,Guid tenant,Guid connection,string keyId,string eventId,byte[] body,byte[] key,CancellationToken cancellation=default)
    {
        var timestamp=DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var prefix=Encoding.UTF8.GetBytes($"crm-direct-webhook-v1\nPOST\n/api/v1/integrations/direct-events\n{connection:D}\n{keyId}\n{timestamp}\n{eventId}\n1\n");
        var signature="v1="+Convert.ToHexStringLower(HMACSHA256.HashData(key,prefix.Concat(body).ToArray()));
        using var request=new HttpRequestMessage(HttpMethod.Post,"/api/v1/integrations/direct-events");request.Content=new ByteArrayContent(body);request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/cloudevents+json");
        request.Headers.Add("X-Connection-Id",connection.ToString("D"));request.Headers.Add("X-Webhook-Key-Id",keyId);request.Headers.Add("X-Event-Timestamp",timestamp);request.Headers.Add("X-Event-Id",eventId);request.Headers.Add("X-Event-Schema-Version","1");request.Headers.Add("X-Event-Signature",signature);
        return await client.SendAsync(request,cancellation);
    }
    private sealed class TestRawTarget:IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)=>app=>
        {
            app.Use(async(context,proceed)=>{var feature=context.Features.Get<IHttpRequestFeature>();if(feature is not null && string.IsNullOrEmpty(feature.RawTarget))feature.RawTarget=(context.Request.PathBase+context.Request.Path).Value+context.Request.QueryString.Value;await proceed();});next(app);
        };
    }
    private static async Task SetTenant(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant)
    {await using var cmd=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx);cmd.Parameters.AddWithValue(tenant.ToString());await cmd.ExecuteNonQueryAsync();}
}
