using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Api.Integrations;
using Platform.Api.Operations;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration.Fixtures;

internal sealed class TradingIngressHarness(bool dropFirstAck = true) : IAsyncDisposable
{
    private readonly PostgresFixture db = new(durableCommits:true);
    private readonly OpenBaoFixture bao = new();
    private readonly Guid tenant=Guid.NewGuid(), operation=Guid.NewGuid();
    private Guid connection;
    private readonly byte[] hmac=Enumerable.Repeat((byte)42,32).ToArray(), dedupKey=Enumerable.Repeat((byte)41,32).ToArray();
    private readonly string directory=Path.Combine(Path.GetTempPath(),"trading-ingress-"+Guid.NewGuid().ToString("N"));
    private HttpClient admin=null!;
    private OpenBaoIdentity inbound=null!, dedup=null!, encrypt=null!;
    private NpgsqlDataSource appSource=null!, ingressSource=null!;
    private WebApplication web=null!;
    private X509Certificate2 certificate=null!;
    private readonly List<(Guid Id,string Status)> observed = new();
    private string address=null!;

    private async Task Configure(string path,object value)
    { using var response=await admin.PostAsJsonAsync("v1/"+path,value); response.EnsureSuccessStatusCode(); }

    private async Task<OpenBaoIdentity> Identity(string role,string path,string capability)
    {
        await Configure("sys/policies/acl/"+role,new {policy=$"path \"{path}\" {{ capabilities = [\"{capability}\"] }}"});
        await Configure("auth/approle/role/"+role,new {token_policies=role,token_ttl=900,token_max_ttl=3600,secret_id_num_uses=1,secret_id_ttl=300});
        var roleId=await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/"+role+"/role-id");
        using var request=new HttpRequestMessage(HttpMethod.Post,"v1/auth/approle/role/"+role+"/secret-id");request.Headers.Add("X-Vault-Wrap-TTL","5m");
        using var response=await admin.SendAsync(request);response.EnsureSuccessStatusCode();var wrap=await response.Content.ReadFromJsonAsync<JsonElement>();
        return new OpenBaoIdentity(bao.Address,bao.Authority,role,roleId.GetProperty("data").GetProperty("role_id").GetString()!,wrap.GetProperty("wrap_info").GetProperty("token").GetString()!);
    }
    private static async Task Tenant(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant)
    {await using var cmd=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",c,tx);cmd.Parameters.AddWithValue(tenant.ToString());await cmd.ExecuteNonQueryAsync();}

    internal async Task StartAsync()
    {
        Directory.CreateDirectory(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        await db.InitializeAsync();await bao.StartAsync();await bao.InitializeAsync();await bao.UnsealAsync();admin=bao.CreateOperatorClient();
        await Configure("sys/mounts/secret",new {type="kv",options=new {version="2"}});
        await Configure("secret/data/platform/direct-inbox-dedup/v1",new {data=new {value=Convert.ToBase64String(dedupKey)},options=new {cas=0}});
        await Configure("sys/mounts/inbox-transit",new {type="transit"});await Configure("inbox-transit/keys/inbox",new {type="aes256-gcm96"});await Configure("sys/auth/approle",new {type="approle"});
        await using var issuer=await FakeOidcIssuer.StartAsync();
        var issuerText=issuer.Issuer.AbsoluteUri;
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();await using(var ctx=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,p=>p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options))await ctx.Database.MigrateAsync();
            await DatabaseRoleGrants.ApplyAsync(owner,db.ApplicationRole,default);
            await using(var insert=new NpgsqlCommand("INSERT INTO platform.tenants VALUES($1,'A','active',now())",owner)){insert.Parameters.AddWithValue(tenant);await insert.ExecuteNonQueryAsync();}
            await using(var insert=new NpgsqlCommand("INSERT INTO integration.direct_inbox_dedup_authority(singleton,key_version,fingerprint) VALUES(true,1,$1)",owner)){insert.Parameters.AddWithValue(DirectInboxDedupKey.Fingerprint(dedupKey));await insert.ExecuteNonQueryAsync();}
            await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);
            await using(var membership=new NpgsqlCommand("INSERT INTO platform.memberships VALUES($1,gen_random_uuid(),$2,'owner','owner','active',1)",owner,tx)){membership.Parameters.AddWithValue(tenant);membership.Parameters.AddWithValue(issuerText);await membership.ExecuteNonQueryAsync();}
            await using(var staff=new NpgsqlCommand("INSERT INTO platform.staff_bindings VALUES($1,'owner','active','ticket')",owner,tx)){staff.Parameters.AddWithValue(issuerText);await staff.ExecuteNonQueryAsync();}
            await tx.CommitAsync();
        }
        await using(var factory=new ApiFactory(new Dictionary<string,string?> { ["DirectConnections:LifecycleEnabled"]="true",["ConnectionStrings:Platform"]=db.ApplicationConnectionString,["Oidc:Issuer"]=issuerText,["Oidc:MetadataAddress"]=new Uri(issuer.Issuer,".well-known/openid-configuration").AbsoluteUri }))
        {
            using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new(){Subject="owner",Role="owner",Scope="integrations.install"}));client.DefaultRequestHeaders.Add("X-Tenant-Id",tenant.ToString());
            using(var created=await client.PostAsJsonAsync("/api/v1/integrations/connections",new{name="Trading fixture",baseUrl="https://example.test"}))
            {Assert.Equal(HttpStatusCode.Created,created.StatusCode);var doc=await created.Content.ReadFromJsonAsync<JsonElement>();connection=doc.GetProperty("id").GetGuid();}
            var schema=JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root,"examples/direct-integration/contracts/trading-data.schema.json")))!;
            var body=new JsonObject {["source"]="trading",["type"]="example.trading.threshold-reached.v1",["schemaVersion"]=1,["emailPointer"]="/email",["dataSchema"]=schema};
            using(var request=new HttpRequestMessage(HttpMethod.Put,$"/api/v1/integrations/connections/{connection:D}/event-catalog/1"))
            {request.Headers.IfMatch.Add(new EntityTagHeaderValue("\"v1\""));request.Content=JsonContent.Create(body);using var response=await client.SendAsync(request);Assert.Equal(HttpStatusCode.Created,response.StatusCode);}
            await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);
                await using(var insert=new NpgsqlCommand("INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,gen_random_uuid(),$4,'owner','inbound-hmac',decode(repeat('00',32),'hex'),2,'published')",owner,tx))
                {insert.Parameters.AddWithValue(tenant);insert.Parameters.AddWithValue(connection);insert.Parameters.AddWithValue(operation);insert.Parameters.AddWithValue(issuerText);await insert.ExecuteNonQueryAsync();}
                await using(var insert=new NpgsqlCommand("INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,'synthetic','active')",owner,tx))
                {insert.Parameters.AddWithValue(tenant);insert.Parameters.AddWithValue(connection);insert.Parameters.AddWithValue(operation);await insert.ExecuteNonQueryAsync();}
                await tx.CommitAsync();
            }
            using(var request=new HttpRequestMessage(HttpMethod.Post,$"/api/v1/integrations/connections/{connection:D}/activate"))
            {request.Headers.IfMatch.Add(new EntityTagHeaderValue("\"v2\""));using var response=await client.SendAsync(request);Assert.Equal(HttpStatusCode.OK,response.StatusCode);}
        }
        var secretPath=$"secret/data/direct/{tenant:D}/{connection:D}/inbound-hmac/{operation:D}";
        await Configure(secretPath,new {data=new {operation_id=operation,value=Convert.ToBase64String(hmac)},options=new {cas=0}});
        inbound=await Identity("test-binding",secretPath,"read");dedup=await Identity("test-dedup","secret/data/platform/direct-inbox-dedup/v1","read");encrypt=await Identity("test-encrypt","inbox-transit/encrypt/inbox","update");
        var login="sim_ingress_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");
        await using(var root=new NpgsqlConnection(db.AdminConnectionString)){await root.OpenAsync();await PostgresFixture.ExecuteAsync(root,$"CREATE ROLE crm_direct_inbox_ingress NOLOGIN; CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT crm_direct_inbox_ingress TO {PostgresFixture.Quote(login)}; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString)){await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,"GRANT USAGE ON SCHEMA platform TO crm_direct_inbox_ingress; GRANT EXECUTE ON FUNCTION platform.ingress_direct_inbox_probe(uuid,uuid,uuid,bigint,bytea,bytea,integer),platform.ingress_direct_inbox_admit(uuid,uuid,uuid,bigint,uuid,bytea,bytea,integer,text) TO crm_direct_inbox_ingress");}
        appSource=NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString){MaxPoolSize=24}.ConnectionString);ingressSource=NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password,MaxPoolSize=24}.ConnectionString);
        var guard=new DirectInboxDedupGuard(appSource,new DirectInboxDedupOpenBao(dedup).ReadAsync);var transit=new DirectInboxTransit(encrypt,null!);var store=new DirectEventInboxStore(ingressSource,guard,transit.EncryptAsync);
        var resolver=new DirectEventPostgresBindingResolver(appSource,(t,c)=>new OpenBaoDirectSecretStore(inbound,t,c,"inbound-hmac",NullLogger<OpenBaoDirectSecretStore>.Instance));
        var limiter=new DirectEventRateLimiter(300,TimeSpan.FromMinutes(1));var verifier=new DirectEventVerifier(resolver,limiter);
        var runtime=new DirectEventIngressRuntime(limiter,128,TimeSpan.FromSeconds(10),async(request,ct)=>{var v=await verifier.VerifyAfterRateLimitAsync(request,ct);return v.Success?await store.AdmitAsync(v,ct):new DirectEventAdmissionResult(v.StatusCode,v.Reason,v.CorrelationId);});
        using var rsa=RSA.Create(2048);var certRequest=new CertificateRequest("CN=localhost",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);var san=new SubjectAlternativeNameBuilder();san.AddDnsName("localhost");certRequest.CertificateExtensions.Add(san.Build());certRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));certificate=certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName="Testing" });builder.Logging.ClearProviders();builder.Configuration["DirectEvents:Enabled"]="true";builder.Services.AddSingleton(runtime);builder.WebHost.ConfigureKestrel(o=>o.Listen(IPAddress.Loopback,0,l=>l.UseHttps(certificate)));
        web=builder.Build();web.UseOperationalErrors();
        web.Use(async(ctx,next)=>{var original=ctx.Response.Body;await using var buffer=new MemoryStream();ctx.Response.Body=buffer;await next();ctx.Response.Body=original;buffer.Position=0;if(ctx.Response.StatusCode!=202){await buffer.CopyToAsync(original);return;}using var doc=await JsonDocument.ParseAsync(buffer);var root=doc.RootElement;int count;lock(observed){observed.Add((root.GetProperty("inboxId").GetGuid(),root.GetProperty("status").GetString()!));count=observed.Count;}if(dropFirstAck && count==1){ctx.Abort();return;}buffer.Position=0;await buffer.CopyToAsync(original);});
        web.MapDirectEventIngressEndpoints();await web.StartAsync();address=web.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single().Replace("127.0.0.1","localhost");
    }

    internal async Task<(Guid FirstId,string FirstStatus,Guid RetryId,string RetryStatus)> SendAndRetryAsync()
    {
        var script=Path.Combine(ContainerImages.Root,"examples/direct-integration/trading/sender.py");
        var ca=Path.Combine(directory,"ca.pem");var secret=Path.Combine(directory,"secret");var config=Path.Combine(directory,"config.json");var outbox=Path.Combine(directory,"trading.sqlite");
        await File.WriteAllTextAsync(ca,certificate.ExportCertificatePem());await File.WriteAllBytesAsync(secret,hmac);File.SetUnixFileMode(secret,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        await File.WriteAllTextAsync(config,JsonSerializer.Serialize(new {endpoint=address+"/api/v1/integrations/direct-events",connection_id=connection.ToString("D"),key_id="synthetic",schema_version=1,secret_file=secret}));
        var body="{\"specversion\":\"1.0\",\"id\":\"event-1\",\"source\":\"trading\",\"type\":\"example.trading.threshold-reached.v1\",\"time\":\"2026-12-04T12:00:00Z\",\"data\":{\"email\":\"person@example.invalid\",\"lot\":10}}";
        async Task Run(string command,bool input=false)
        {
            var start=new ProcessStartInfo("python3") {RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false};
            foreach(var arg in new[]{script,command,"--db",outbox})start.ArgumentList.Add(arg);
            if(command=="deliver"){start.ArgumentList.Add("--config");start.ArgumentList.Add(config);start.Environment["SSL_CERT_FILE"]=ca;}
            using var process=Process.Start(start)!;if(input)await process.StandardInput.WriteAsync(body);process.StandardInput.Close();
            var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(process.ExitCode==0,"TRADING_PROCESS_FAILED");Assert.DoesNotContain("person@example.invalid",await output);Assert.DoesNotContain("person@example.invalid",await error);
        }
        await Run("enqueue",true);await Run("deliver");await Task.Delay(TimeSpan.FromMilliseconds(1100));await Run("deliver");
        Assert.Equal(2,observed.Count);return(observed[0].Id,observed[0].Status,observed[1].Id,observed[1].Status);
    }

    internal async Task<List<(Guid Id,string Status)>> SendConcurrentAsync()
    {
        var ca=Path.Combine(directory,"concurrent-ca.pem"); var secret=Path.Combine(directory,"concurrent-key");
        await File.WriteAllTextAsync(ca,certificate.ExportCertificatePem());await File.WriteAllBytesAsync(secret,hmac);File.SetUnixFileMode(secret,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        var start=new ProcessStartInfo("python3") {RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false};
        foreach(var arg in new[]{Path.Combine(ContainerImages.Root,"tests/Integration/fixtures/trading_concurrent.py"),Path.Combine(ContainerImages.Root,"examples/direct-integration/trading/sender.py"),address,connection.ToString("D"),secret,ca})start.ArgumentList.Add(arg);
        using var process=Process.Start(start)!;var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
        try {await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));} catch(TimeoutException){process.Kill(true);await process.WaitForExitAsync();throw;}
        Assert.True(process.ExitCode==0,"TRADING_CONCURRENT_PROCESS_FAILED");
        Assert.DoesNotContain("person@example.invalid",await error);
        using var doc=JsonDocument.Parse(await output);
        var receipts=doc.RootElement.GetProperty("receipts");
        Assert.Equal(409,doc.RootElement.GetProperty("conflict").GetProperty("error").GetInt32());
        Assert.Equal("EVENT_ID_CONFLICT",doc.RootElement.GetProperty("conflict").GetProperty("reason").GetString());
        Assert.All(receipts.EnumerateArray(),element=>Assert.False(element.TryGetProperty("error",out _),"TRADING_CONCURRENT_REQUEST_FAILED"));
        return receipts.EnumerateArray().Select(element=>(element.GetProperty("id").GetGuid(),element.GetProperty("status").GetString()!)).ToList();
    }

    internal async Task<(string ProjectionReason,int StaleStatus,int AttachStatus,int ReplayStatus,int TimelineCount)> ReviewAndAttachAsync(Guid inbox)
    {
        await using var issuer=await FakeOidcIssuer.StartAsync();
        var issuerText=issuer.Issuer.AbsoluteUri;var other=Guid.NewGuid();var contact=Guid.NewGuid();
        var projectionLogin="sim_projection_"+Guid.NewGuid().ToString("N");var projectionPassword=Guid.NewGuid().ToString("N");
        await using(var root=new NpgsqlConnection(db.AdminConnectionString))
        {await root.OpenAsync();await PostgresFixture.ExecuteAsync(root,$"CREATE ROLE {PostgresFixture.Quote(projectionLogin)} LOGIN PASSWORD '{projectionPassword}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(projectionLogin)}");}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();
            await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO {PostgresFixture.Quote(projectionLogin)}; GRANT EXECUTE ON FUNCTION platform.claim_direct_projection(uuid,text,integer),platform.read_direct_projection(uuid,uuid,uuid),platform.publish_direct_projection(uuid,uuid,uuid,bytea,text,text) TO {PostgresFixture.Quote(projectionLogin)}");
            await using(var tenantInsert=new NpgsqlCommand("INSERT INTO platform.tenants VALUES($1,'B','active',now())",owner)){tenantInsert.Parameters.AddWithValue(other);await tenantInsert.ExecuteNonQueryAsync();}
            await using(var tx=await owner.BeginTransactionAsync())
            {
                await Tenant(owner,tx,tenant);
                await using(var membership=new NpgsqlCommand("INSERT INTO platform.memberships VALUES($1,gen_random_uuid(),$2,'owner','owner','active',1)",owner,tx)){membership.Parameters.AddWithValue(tenant);membership.Parameters.AddWithValue(issuerText);await membership.ExecuteNonQueryAsync();}
                await using(var staff=new NpgsqlCommand("INSERT INTO platform.staff_bindings VALUES($1,'owner','active','ticket')",owner,tx)){staff.Parameters.AddWithValue(issuerText);await staff.ExecuteNonQueryAsync();}
                await using(var contactCount=new NpgsqlCommand("SELECT count(*) FROM crm.contacts WHERE tenant_id=$1",owner,tx)){contactCount.Parameters.AddWithValue(tenant);Assert.Equal(0L,await contactCount.ExecuteScalarAsync());}
                await tx.CommitAsync();
            }
            await using(var tx=await owner.BeginTransactionAsync())
            {await Tenant(owner,tx,other);await using var foreign=new NpgsqlCommand("INSERT INTO crm.contacts(tenant_id,id,display_name,email) VALUES($1,gen_random_uuid(),'Foreign','person@example.invalid')",owner,tx);foreign.Parameters.AddWithValue(other);await foreign.ExecuteNonQueryAsync();await tx.CommitAsync();}
        }
        using var projectionIdentity=await Identity("test-projection-decrypt","inbox-transit/decrypt/inbox","update");
        var transit=new DirectInboxTransit(encrypt,projectionIdentity);
        await using var source=NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=projectionLogin,Password=projectionPassword}.ConnectionString);
        var processor=new DirectTimelineProjection(source,transit.DecryptAsync);
        var lease=await processor.ClaimAsync(tenant,"fixture",TimeSpan.FromSeconds(60),default);Assert.NotNull(lease);Assert.Equal(inbox,lease.InboxId);
        var prepared=await processor.PrepareAsync(tenant,lease,default);Assert.Null(prepared.ContactId);
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);await using var cmd=new NpgsqlCommand("INSERT INTO crm.contacts(tenant_id,id,display_name,email) VALUES($1,$2,'Local','person@example.invalid')",owner,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(contact);await cmd.ExecuteNonQueryAsync();await tx.CommitAsync();}
        await Configure("sys/policies/acl/test-review",new {policy="path \"inbox-transit/decrypt/inbox\" { capabilities = [\"update\"] }"});
        await Configure("auth/approle/role/test-review",new {token_policies="test-review",token_ttl=900,token_max_ttl=3600,secret_id_num_uses=1,secret_id_ttl=300});
        var role=await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/test-review/role-id");
        using var wrapRequest=new HttpRequestMessage(HttpMethod.Post,"v1/auth/approle/role/test-review/secret-id");wrapRequest.Headers.Add("X-Vault-Wrap-TTL","5m");using var wrappedResponse=await admin.SendAsync(wrapRequest);wrappedResponse.EnsureSuccessStatusCode();var wrapped=await wrappedResponse.Content.ReadFromJsonAsync<JsonElement>();
        string WritePrivate(string name,string value)
        {var path=Path.Combine(directory,name);using var file=new FileStream(path,new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write,UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite});using var writer=new StreamWriter(file);writer.Write(value);return path;}
        await using var factory=new ApiFactory(new Dictionary<string,string?> {
            ["ConnectionStrings:Platform"]=db.ApplicationConnectionString,["Oidc:Issuer"]=issuerText,["Oidc:MetadataAddress"]=new Uri(issuer.Issuer,".well-known/openid-configuration").AbsoluteUri,
            ["DirectEvents:Review:BaoOrigin"]=bao.Address.AbsoluteUri,["DirectEvents:Review:DecryptRole"]="test-review",
            ["DirectEvents:Review:AuthorityFile"]=WritePrivate("review-ca",bao.Authority.ExportCertificatePem()),
            ["DirectEvents:Review:DecryptWrapperFile"]=WritePrivate("review-wrapper",wrapped.GetProperty("wrap_info").GetProperty("token").GetString()!),
            ["DirectEvents:Review:DecryptRoleIdFile"]=WritePrivate("review-role",role.GetProperty("data").GetProperty("role_id").GetString()!) });
        using var client=factory.CreateClient();client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new(){Subject="owner",Role="owner",Scope="integrations.install"}));client.DefaultRequestHeaders.Add("X-Tenant-Id",tenant.ToString());
        async Task<int> Attach(string version)
        {using var req=new HttpRequestMessage(HttpMethod.Post,$"/api/v1/integrations/event-reviews/{inbox:D}/attach");req.Headers.IfMatch.Add(new EntityTagHeaderValue(version));req.Content=JsonContent.Create(new {contactId=contact});using var response=await client.SendAsync(req);return (int)response.StatusCode;}
        var stale=await Attach("\"v2\"");var attached=await Attach("\"v1\"");var replay=await Attach("\"v1\"");
        await using var verify=new NpgsqlConnection(db.MigrationConnectionString);await verify.OpenAsync();await using var verifyTx=await verify.BeginTransactionAsync();await Tenant(verify,verifyTx,tenant);await using var countEntries=new NpgsqlCommand("SELECT count(*) FROM crm.timeline_entries WHERE tenant_id=$1 AND inbox_id=$2",verify,verifyTx);countEntries.Parameters.AddWithValue(tenant);countEntries.Parameters.AddWithValue(inbox);var count=Convert.ToInt32(await countEntries.ExecuteScalarAsync());
        return(prepared.Reason,stale,attached,replay,count);
    }

    internal async Task<string> SendAfterFenceAsync(bool revokeKey)
    {
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await using var tx=await owner.BeginTransactionAsync();await Tenant(owner,tx,tenant);
         var sql=revokeKey?"UPDATE integration.direct_credential_bindings SET status='revoked' WHERE tenant_id=$1 AND connection_id=$2 AND slot='inbound-hmac'":"UPDATE integration.direct_connections SET state='disabled' WHERE tenant_id=$1 AND id=$2";
         await using var cmd=new NpgsqlCommand(sql,owner,tx);cmd.Parameters.AddWithValue(tenant);cmd.Parameters.AddWithValue(connection);await cmd.ExecuteNonQueryAsync();await tx.CommitAsync();}
        var script=Path.Combine(ContainerImages.Root,"examples/direct-integration/trading/sender.py");
        var ca=Path.Combine(directory,"fence-ca.pem");var secret=Path.Combine(directory,"fence-key");var config=Path.Combine(directory,"fence-config.json");var outbox=Path.Combine(directory,"fence.sqlite");
        await File.WriteAllTextAsync(ca,certificate.ExportCertificatePem());await File.WriteAllBytesAsync(secret,hmac);File.SetUnixFileMode(secret,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        await File.WriteAllTextAsync(config,JsonSerializer.Serialize(new {endpoint=address+"/api/v1/integrations/direct-events",connection_id=connection.ToString("D"),key_id="synthetic",schema_version=1,secret_file=secret}));
        var body="{\"specversion\":\"1.0\",\"id\":\"event-fence\",\"source\":\"trading\",\"type\":\"example.trading.threshold-reached.v1\",\"time\":\"2026-12-04T12:00:00Z\",\"data\":{\"email\":\"person@example.invalid\",\"lot\":10}}";
        async Task<string> Run(string command,bool input)
        {
            var start=new ProcessStartInfo("python3"){RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false};
            foreach(var arg in new[]{script,command,"--db",outbox})start.ArgumentList.Add(arg);
            if(command=="deliver"){start.ArgumentList.Add("--config");start.ArgumentList.Add(config);start.Environment["SSL_CERT_FILE"]=ca;}
            using var process=Process.Start(start)!;if(input)await process.StandardInput.WriteAsync(body);process.StandardInput.Close();
            var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(process.ExitCode==0,"TRADING_PROCESS_FAILED");Assert.DoesNotContain("person@example.invalid",await error);return await output;
        }
        await Run("enqueue",true);var result=await Run("deliver",false);using var json=JsonDocument.Parse(result);return json.RootElement.GetProperty("state").GetString()!;
    }

    internal async Task<int> CatalogAuditCountAsync()
    {await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);await using var cmd=new NpgsqlCommand("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='connection.event_catalog_created'",c,tx);cmd.Parameters.AddWithValue(tenant);return Convert.ToInt32(await cmd.ExecuteScalarAsync());}

    internal async Task<int> InboxCountAsync()
    {await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();await using var tx=await c.BeginTransactionAsync();await Tenant(c,tx,tenant);await using var cmd=new NpgsqlCommand("SELECT count(*) FROM integration.direct_event_inbox WHERE tenant_id=$1",c,tx);cmd.Parameters.AddWithValue(tenant);return Convert.ToInt32(await cmd.ExecuteScalarAsync());}

    public async ValueTask DisposeAsync()
    {if(web is not null){await web.StopAsync();await web.DisposeAsync();}certificate?.Dispose();if(appSource is not null)await appSource.DisposeAsync();if(ingressSource is not null)await ingressSource.DisposeAsync();inbound?.Dispose();dedup?.Dispose();encrypt?.Dispose();admin?.Dispose();await bao.DisposeAsync();await db.DisposeAsync();if(Directory.Exists(directory))Directory.Delete(directory,true);}
}
