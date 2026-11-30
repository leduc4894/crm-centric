using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Buffers.Text;
using System.Data;
using NSec.Cryptography;
using Integration.Fixtures;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Platform.Api.Identity;
using Platform.Api.Integration;
using Platform.Infrastructure.Integration;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class InstallationEndpointTests : IAsyncLifetime
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Approval_endpoint_acknowledges_only_after_verified_worker_commit(bool disableOnly)
    {
        var fixture=Path.Combine(AppContext.BaseDirectory,"../../../../Contract/fixtures/wave3-publisher/manifest.json");
        var body=await File.ReadAllBytesAsync(fixture);
        using var key=Key.Create(SignatureAlgorithm.Ed25519);
        var sidecar=JsonSerializer.SerializeToUtf8Bytes(new { algorithm="Ed25519",keyId="key-1",signature=Base64Url.EncodeToString(SignatureAlgorithm.Ed25519.Sign(key,body)) });
        var trust=JsonSerializer.SerializeToUtf8Bytes(new { publishers=new[] { new { moduleId="com.example.demo",keyId="key-1",publicKey=Convert.ToBase64String(key.PublicKey.Export(KeyBlobFormat.RawPublicKey)),status="active",allowedOrigins=new[] { "https://demo.example.net" } } },namespaces=new[] { new { moduleId="com.example.demo",prefix="demo." } } });
        await Execute("SELECT platform.replace_installation_trust($1,$2,$3)",trust,Guid.NewGuid(),0L);
        await Execute("SELECT platform.replace_installation_egress_policy_with_networks($1,$2,$3,$4)",new[] { "https://demo.example.net" },Array.Empty<string>(),Guid.NewGuid(),0L);
        using var created=await Post("{\"manifestUrl\":\"https://demo.example.net/manifest.json\"}");
        Assert.Equal(HttpStatusCode.Accepted,created.StatusCode);
        using var receipt=JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var installation=receipt.RootElement.GetProperty("installationId").GetGuid();
        var work=Assert.IsType<Guid>(await Execute("SELECT work_id FROM platform.claim_installation_work($1)",tenant));
        var token=(long)(await Execute("SELECT claim_token FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work))!;
        var source=new Uri("https://demo.example.net/manifest.json");
        await using (var transaction=await owner.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            Assert.True(await InstallationSignedManifestStore.StoreAsync(owner,transaction,tenant,work,token,new([.. body],source),new([.. sidecar],new Uri(source+".sig.json")),default));
            await transaction.CommitAsync();
        }
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName,"CrmPlatform.sln"))) root=root.Parent;
        Assert.NotNull(root);
        var files=new[] { "demo-event.schema.json","demo-echo-input.schema.json","demo-echo-output.schema.json","demo-panel.schema.json" };
        for (var index=0;index<files.Length;index++)
        {
            var bytes=await File.ReadAllBytesAsync(Path.Combine(root.FullName,"docs/contracts",files[index]));
            await Execute("INSERT INTO platform.installation_schema_snapshots(tenant_id,installation_id,ordinal,uri,version,sha256,bytes) VALUES($1,$2,$3,$4,'1',$5,$6)",tenant,installation,index,"https://demo.example.net/schemas/"+files[index],Convert.ToHexStringLower(SHA256.HashData(bytes)),bytes);
        }
        await Execute("UPDATE platform.installation_manifest_snapshots SET schemas_verified=true WHERE tenant_id=$1 AND installation_id=$2",tenant,installation);
        await Execute("UPDATE platform.installation_work SET state='completed',lease_until=NULL WHERE tenant_id=$1 AND id=$2",tenant,work);
        await Execute("UPDATE platform.installations SET phase='pending_approval',revision=revision+1 WHERE tenant_id=$1 AND id=$2",tenant,installation);
        var schemaHashes=(string[])(await Execute("SELECT array_agg(DISTINCT sha256) FROM platform.installation_schema_snapshots WHERE tenant_id=$1 AND installation_id=$2",tenant,installation))!;
        using var request=new HttpRequestMessage(HttpMethod.Post,$"/api/v1/integrations/installations/{installation:D}/approvals");
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject="admin",Scope="integrations.install" }));
        request.Headers.Add("X-Tenant-Id",tenant.ToString()); request.Headers.TryAddWithoutValidation("If-Match","\"v3\"");
        request.Content=new StringContent(JsonSerializer.Serialize(new { manifestHash=Convert.ToHexStringLower(SHA256.HashData(body)),schemaHashes,grantedScopes=Array.Empty<string>(),approvedOrigins=Array.Empty<string>() }),Encoding.UTF8,"application/json");
        var responseTask=client.SendAsync(request);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        long queued=0;
        while (!timeout.IsCancellationRequested)
        {
            queued=(long)(await Execute("SELECT count(*) FROM platform.installation_approval_requests WHERE tenant_id=$1",tenant))!;
            if (queued==1) break;
            await Task.Delay(50,timeout.Token);
        }
        Assert.Equal(1,queued); Assert.False(responseTask.IsCompleted);
        Assert.True(await InstallationConsentWorker.ProcessApprovalOneAsync(owner,tenant,timeout.Token));
        using var response=await responseTask.WaitAsync(timeout.Token);
        Assert.Equal(HttpStatusCode.OK,response.StatusCode); Assert.Equal("\"v4\"",response.Headers.ETag?.ToString());
        Assert.Equal("activating",await Execute("SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,installation));
        Assert.Equal(1L,await Execute("SELECT count(*) FROM platform.installation_approvals WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
        async Task<HttpResponseMessage> Retry(Guid selected,string subject)
        {
            using var retry=new HttpRequestMessage(HttpMethod.Post,$"/api/v1/integrations/installations/{installation:D}/approvals");
            retry.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject=subject,Scope="integrations.install" }));
            retry.Headers.Add("X-Tenant-Id",selected.ToString()); retry.Headers.TryAddWithoutValidation("If-Match","\"v3\"");
            retry.Content=new StringContent(JsonSerializer.Serialize(new { manifestHash=Convert.ToHexStringLower(SHA256.HashData(body)),schemaHashes,grantedScopes=Array.Empty<string>(),approvedOrigins=Array.Empty<string>() }),Encoding.UTF8,"application/json");
            return await client.SendAsync(retry);
        }
        using (var stale=await Retry(tenant,"admin")) Assert.Equal(HttpStatusCode.PreconditionFailed,stale.StatusCode);
        using (var crossTenant=await Retry(other,"other")) Assert.Equal(HttpStatusCode.NotFound,crossTenant.StatusCode);
        using (var nonAdmin=await Retry(tenant,"agent")) Assert.Equal(HttpStatusCode.Forbidden,nonAdmin.StatusCode);
        await Execute("INSERT INTO platform.installation_credential_intents(tenant_id,operation_id,installation_id,work_id,approval_revision,generation_id,purpose,binding_fingerprint,actor_issuer,actor_subject,correlation_id,state) VALUES($1,$2,$3,$4,3,$5,'challenge',repeat('a',64),$6,'admin',$7,'writing')",
            tenant,Guid.NewGuid(),installation,work,Guid.NewGuid(),issuer.Issuer.AbsoluteUri,Guid.NewGuid());
        async Task<HttpResponseMessage> Cancel()
        {
            using var cancel=new HttpRequestMessage(disableOnly ? HttpMethod.Patch : HttpMethod.Delete,$"/api/v1/integrations/installations/{installation:D}");
            if (disableOnly) cancel.Content=new StringContent("""{"state":"disabled"}""",Encoding.UTF8,"application/json");
            cancel.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject="admin",Scope="integrations.install" }));
            cancel.Headers.Add("X-Tenant-Id",tenant.ToString());
            cancel.Headers.TryAddWithoutValidation("If-Match","\"v4\"");
            return await client.SendAsync(cancel);
        }
        foreach (var send in new Func<Task<HttpResponseMessage>>[] { Cancel,Cancel,()=>Get(installation,tenant),()=>List(tenant) })
        {
            using var pending=await send();
            Assert.Equal(HttpStatusCode.ServiceUnavailable,pending.StatusCode);
            using var problem=JsonDocument.Parse(await pending.Content.ReadAsStringAsync());
            Assert.Equal("INSTALL_DISABLE_PENDING",problem.RootElement.GetProperty("reasonToken").GetString());
            Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("correlationId").GetString()));
        }
        Assert.Equal(1L,await Execute("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.disable_requested'",tenant,installation));
        Assert.Equal(disableOnly ? 0L : 1L,await Execute("SELECT count(*) FROM platform.installation_uninstall_requests WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
    }

    [Fact]
    public async Task Approval_endpoint_requires_strong_revision_and_exact_body()
    {
        async Task<HttpResponseMessage> Send(string body,string? ifMatch)
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,$"/api/v1/integrations/installations/{Guid.NewGuid():D}/approvals");
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject="admin",Scope="integrations.install" }));
            request.Headers.Add("X-Tenant-Id",tenant.ToString());
            if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match",ifMatch);
            request.Content=new StringContent(body,Encoding.UTF8,"application/json"); return await client.SendAsync(request);
        }
        var valid=$$"""{"manifestHash":"{{new string('a',64)}}","schemaHashes":[],"grantedScopes":[],"approvedOrigins":[]}""";
        using (var missing=await Send(valid,null)) Assert.Equal((HttpStatusCode)428,missing.StatusCode);
        using (var malformed=await Send(valid,"W/\"v1\"")) Assert.Equal(HttpStatusCode.BadRequest,malformed.StatusCode);
        using (var invalid=await Send($$"""{"manifestHash":"{{new string('a',64)}}","schemaHashes":[],"grantedScopes":[],"approvedOrigins":[],"extra":true}""","\"v1\""))
            Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);
    }

    [Fact]
    public async Task Existing_uninstall_requests_receive_audit_on_upgrade()
    {
        using var accepted=await Post("{\"manifestUrl\":\"https://example.test/a\"}");
        using var receipt=JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
        var id=receipt.RootElement.GetProperty("installationId").GetGuid(); var generation=Guid.NewGuid();
        await Execute("SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        await Execute("INSERT INTO platform.installation_manifest_snapshots(tenant_id,installation_id,manifest_bytes,manifest_hash,module_id,version,requested_scopes,requested_origins,schema_origins,trust_revision,sidecar_bytes,sidecar_hash,publisher_key_id,sidecar_url) VALUES($1,$2,convert_to('fixture','UTF8'),repeat('a',64),'com.example.demo','1.0.0',ARRAY[]::text[],ARRAY['https://example.test'],ARRAY[]::text[],1,convert_to('sidecar','UTF8'),encode(sha256(convert_to('sidecar','UTF8')),'hex'),'key-1','https://example.test/a.sig.json')",tenant,id);
        await Execute("INSERT INTO platform.installation_approvals(tenant_id,installation_id,approval_revision,manifest_hash,schema_hashes,granted_scopes,approved_origins,trust_revision,actor_issuer,actor_subject,correlation_id) VALUES($1,$2,3,repeat('a',64),ARRAY[]::text[],ARRAY[]::text[],ARRAY['https://example.test'],1,'issuer','subject',$3)",tenant,id,Guid.NewGuid());
        await Execute("INSERT INTO platform.installation_credential_intents(tenant_id,operation_id,installation_id,work_id,approval_revision,generation_id,purpose,binding_fingerprint,actor_issuer,actor_subject,correlation_id,state,vault_version) SELECT $1,$3,$2,w.id,3,$4,'challenge',repeat('a',64),'issuer','subject',$5,'stored',1 FROM platform.installation_work w WHERE w.tenant_id=$1 AND w.installation_id=$2",tenant,id,Guid.NewGuid(),generation,Guid.NewGuid());
        await Execute("UPDATE platform.installations SET phase='active',revision=6,active_approval_revision=3,active_generation_id=$2,last_health_at=clock_timestamp() WHERE id=$1",id,generation);
        await using var context=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
        var migrator=context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261128770000_InstallationDisableSummary");
        Assert.Equal("pending",await Execute("SELECT platform.request_installation_uninstall($1,$2,$3,'admin',6,$4)",tenant,id,issuer.Issuer.AbsoluteUri,Guid.NewGuid()));
        Assert.Equal(0L,await Execute("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.uninstall_requested'",tenant,id));
        await migrator.MigrateAsync();
        Assert.Equal(1L,await Execute("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.uninstall_requested'",tenant,id));
        await migrator.MigrateAsync();
        Assert.Equal(1L,await Execute("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.uninstall_requested'",tenant,id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Consent_endpoint_acknowledges_only_after_worker_commits_verified_consent(bool delayed)
    {
        var fixture=Path.Combine(AppContext.BaseDirectory,"../../../../Contract/fixtures/wave3-publisher/manifest.json");
        var manifest=JsonNode.Parse(await File.ReadAllBytesAsync(fixture))!;
        manifest["actions"]![0]!["inputSchema"]!["uri"]="https://schemas.example.net/input.json";
        var body=Encoding.UTF8.GetBytes(manifest.ToJsonString());
        using var key=Key.Create(SignatureAlgorithm.Ed25519);
        var sidecar=JsonSerializer.SerializeToUtf8Bytes(new { algorithm="Ed25519",keyId="key-1",signature=Base64Url.EncodeToString(SignatureAlgorithm.Ed25519.Sign(key,body)) });
        var trust=JsonSerializer.SerializeToUtf8Bytes(new { publishers=new[] { new { moduleId="com.example.demo",keyId="key-1",publicKey=Convert.ToBase64String(key.PublicKey.Export(KeyBlobFormat.RawPublicKey)),status="active",allowedOrigins=new[] { "https://demo.example.net" } } },namespaces=new[] { new { moduleId="com.example.demo",prefix="demo." } } });
        await Execute("SELECT platform.replace_installation_trust($1,$2,$3)",trust,Guid.NewGuid(),0L);
        using var created=await Post("{\"manifestUrl\":\"https://demo.example.net/manifest.json\"}");
        Assert.Equal(HttpStatusCode.Accepted,created.StatusCode);
        using var receipt=JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var installation=receipt.RootElement.GetProperty("installationId").GetGuid();
        var claim=await Execute("SELECT work_id FROM platform.claim_installation_work($1)",tenant);
        var work=Assert.IsType<Guid>(claim);
        var token=(long)(await Execute("SELECT claim_token FROM platform.installation_work WHERE tenant_id=$1 AND id=$2",tenant,work))!;
        var source=new Uri("https://demo.example.net/manifest.json");
        await using (var transaction=await owner.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            Assert.True(await InstallationSignedManifestStore.StoreAsync(owner,transaction,tenant,work,token,new([.. body],source),new([.. sidecar],new Uri(source+".sig.json")),default));
            await transaction.CommitAsync();
        }
        using var request=new HttpRequestMessage(HttpMethod.Post,$"/api/v1/integrations/installations/{installation:D}/egress-consents");
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject="admin",Scope="integrations.install" }));
        request.Headers.Add("X-Tenant-Id",tenant.ToString()); request.Headers.TryAddWithoutValidation("If-Match","\"v2\"");
        request.Content=new StringContent(JsonSerializer.Serialize(new { manifestHash=Convert.ToHexStringLower(SHA256.HashData(body)),approvedOrigins=new[] { "https://schemas.example.net" } }),Encoding.UTF8,"application/json");
        var responseTask=client.SendAsync(request);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        long queued=0;
        while (!timeout.IsCancellationRequested)
        {
            queued=(long)(await Execute("SELECT count(*) FROM platform.installation_consent_requests WHERE tenant_id=$1",tenant))!;
            if (queued==1) break;
            await Task.Delay(50,timeout.Token);
        }
        Assert.Equal(1,queued); Assert.False(responseTask.IsCompleted);
        if (delayed)
        {
            using var timedOut=await responseTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(HttpStatusCode.ServiceUnavailable,timedOut.StatusCode);
            Assert.True(await InstallationConsentWorker.ProcessOneAsync(owner,tenant,default));
            Assert.Equal(1L,await Execute("SELECT count(*) FROM platform.installation_egress_consents WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
            return;
        }
        Assert.True(await InstallationConsentWorker.ProcessOneAsync(owner,tenant,timeout.Token));
        using var response=await responseTask.WaitAsync(timeout.Token);
        Assert.Equal(HttpStatusCode.Accepted,response.StatusCode); Assert.Equal("\"v3\"",response.Headers.ETag?.ToString());
        Assert.Equal(1L,await Execute("SELECT count(*) FROM platform.installation_egress_consents WHERE tenant_id=$1 AND installation_id=$2",tenant,installation));
        async Task<HttpResponseMessage> Retry(Guid selected,string subject)
        {
            using var retry=new HttpRequestMessage(HttpMethod.Post,$"/api/v1/integrations/installations/{installation:D}/egress-consents");
            retry.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject=subject,Scope="integrations.install" }));
            retry.Headers.Add("X-Tenant-Id",selected.ToString()); retry.Headers.TryAddWithoutValidation("If-Match","\"v2\"");
            retry.Content=new StringContent(JsonSerializer.Serialize(new { manifestHash=Convert.ToHexStringLower(SHA256.HashData(body)),approvedOrigins=new[] { "https://schemas.example.net" } }),Encoding.UTF8,"application/json");
            return await client.SendAsync(retry);
        }
        using (var stale=await Retry(tenant,"admin")) Assert.Equal(HttpStatusCode.PreconditionFailed,stale.StatusCode);
        using (var crossTenant=await Retry(other,"other")) Assert.Equal(HttpStatusCode.NotFound,crossTenant.StatusCode);
        using (var nonAdmin=await Retry(tenant,"agent")) Assert.Equal(HttpStatusCode.Forbidden,nonAdmin.StatusCode);
    }

    [Fact]
    public async Task Consent_endpoint_enforces_preconditions_and_strict_request_shape()
    {
        async Task<HttpResponseMessage> Send(string body,string? ifMatch)
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,$"/api/v1/integrations/installations/{Guid.NewGuid():D}/egress-consents");
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject="admin",Scope="integrations.install" }));
            request.Headers.Add("X-Tenant-Id",tenant.ToString());
            if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match",ifMatch);
            request.Content=new StringContent(body,Encoding.UTF8,"application/json");
            return await client.SendAsync(request);
        }
        var valid=$$"""{"manifestHash":"{{new string('a',64)}}","approvedOrigins":[]}""";
        using (var missing=await Send(valid,null)) Assert.Equal((HttpStatusCode)428,missing.StatusCode);
        using (var malformed=await Send(valid,"W/\"v1\"")) Assert.Equal(HttpStatusCode.BadRequest,malformed.StatusCode);
        using (var invalid=await Send($$"""{"manifestHash":"{{new string('a',64)}}","approvedOrigins":[],"extra":true}""","\"v1\""))
            Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);
    }

    private sealed class VerifiedIssuer : IInstallationIssuerEvidence { public bool IsVerified(string issuer) => true; }
    private sealed class UnknownCommitStore : IInstallationAcceptanceStore
    {
        public Task<InstallationReceipt> CreateAsync(NpgsqlConnection connection, Guid tenantId, string issuer, string subject,
            Guid idempotencyKey, string canonicalManifestUrl, Guid correlationId, CancellationToken ct) =>
            throw new InvalidOperationException("INSTALL_COMMIT_UNKNOWN");
    }
    private sealed class DropCommitOnceStore(string connectionString) : IInstallationAcceptanceStore
    {
        private int first=1;
        public async Task<InstallationReceipt> CreateAsync(NpgsqlConnection connection,Guid tenantId,string issuer,string subject,
            Guid idempotencyKey,string canonicalManifestUrl,Guid correlationId,CancellationToken ct)
        {
            if (Interlocked.Exchange(ref first,0)==0)
                return await InstallationStore.CreateAsync(connection,tenantId,issuer,subject,idempotencyKey,canonicalManifestUrl,correlationId,ct);
            var original=new NpgsqlConnectionStringBuilder(connectionString) { SslMode=SslMode.Disable,Pooling=false };
            await using var proxy=await PostgresCommitDropProxy.StartAsync(original.Host,original.Port);
            var proxied=new NpgsqlConnectionStringBuilder(original.ConnectionString) { Host="127.0.0.1",Port=proxy.Port };
            await using var actual=new NpgsqlConnection(proxied.ConnectionString);
            await actual.OpenAsync(ct); proxy.DropNextCommitAcknowledgement();
            return await InstallationStore.CreateAsync(actual,tenantId,issuer,subject,idempotencyKey,canonicalManifestUrl,correlationId,ct);
        }
    }
    private readonly PostgresFixture db = new(durableCommits: true);
    private readonly Guid tenant = Guid.NewGuid(), other = Guid.NewGuid();
    private FakeOidcIssuer issuer = null!;
    private ApiFactory root = null!;
    private WebApplicationFactory<Program> factory = null!;
    private HttpClient client = null!;
    private NpgsqlConnection owner = null!;

    public async Task InitializeAsync()
    {
        await db.InitializeAsync();
        issuer = await FakeOidcIssuer.StartAsync();
        owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        await context.Database.MigrateAsync();
        await Execute("SELECT platform.create_tenant_with_owner($1,'Example',$2,'admin','seed')", tenant, issuer.Issuer.AbsoluteUri);
        await Execute("SELECT platform.create_tenant_with_owner($1,'Other',$2,'other','seed')", other, issuer.Issuer.AbsoluteUri);
        await Execute("INSERT INTO platform.staff_bindings(issuer,subject,status,verification_reference) VALUES($1,'admin','active','test'),($1,'agent','active','test'),($1,'other','active','test')", issuer.Issuer.AbsoluteUri);
        await Execute("SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        await Execute("INSERT INTO platform.memberships(tenant_id,id,issuer,subject,role,status,version) VALUES($1,$2,$3,'agent','agent','active',1)", tenant, Guid.NewGuid(), issuer.Issuer.AbsoluteUri);
        await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
        root = new ApiFactory(new Dictionary<string, string?> {
            ["ConnectionStrings:Platform"] = db.ApplicationConnectionString,
            ["Oidc:Issuer"] = issuer.Issuer.AbsoluteUri, ["Oidc:Audience"] = "crm-api",
            ["Oidc:MetadataAddress"] = new Uri(issuer.Issuer, ".well-known/openid-configuration").AbsoluteUri,
            ["Oidc:AllowHttpLoopback"] = "true" });
        factory = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IInstallationIssuerEvidence>(new VerifiedIssuer())));
        client = factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        client?.Dispose(); if (factory is not null) await factory.DisposeAsync();
        if (root is not null) await root.DisposeAsync(); if (owner is not null) await owner.DisposeAsync();
        if (issuer is not null) await issuer.DisposeAsync(); await db.DisposeAsync();
    }

    private async Task<object?> Execute(string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, owner);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return await command.ExecuteScalarAsync();
    }

    private async Task<HttpResponseMessage> Post(string body, Guid? key = null, Guid? selected = null, string subject = "admin", string? scope = "integrations.install", bool duplicateKey = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/integrations/installations");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.IssueToken(new() { Subject = subject, Scope = scope }));
        request.Headers.TryAddWithoutValidation("X-Tenant-Id", (selected ?? tenant).ToString());
        request.Headers.TryAddWithoutValidation("Idempotency-Key", duplicateKey ? new[] { (key ?? Guid.NewGuid()).ToString(), Guid.NewGuid().ToString() } : new[] { (key ?? Guid.NewGuid()).ToString() });
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> Get(Guid id, Guid selected, string subject = "admin", string? scope = "integrations.install")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/integrations/installations/{id:D}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.IssueToken(new() { Subject = subject, Scope = scope }));
        request.Headers.Add("X-Tenant-Id", selected.ToString());
        return await client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> List(Guid selected,string query="",string subject="admin")
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,"/api/v1/integrations/installations"+query);
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject=subject,Scope="integrations.install" }));
        request.Headers.Add("X-Tenant-Id",selected.ToString());
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task List_installations_is_tenant_bound_and_uses_signed_cursor()
    {
        using var first=await Post("{\"manifestUrl\":\"https://example.test/a\"}");
        using var second=await Post("{\"manifestUrl\":\"https://example.test/b\"}");
        Assert.Equal(HttpStatusCode.Accepted,first.StatusCode); Assert.Equal(HttpStatusCode.Accepted,second.StatusCode);
        using var page=await List(tenant,"?limit=1");
        Assert.Equal(HttpStatusCode.OK,page.StatusCode);
        using var json=JsonDocument.Parse(await page.Content.ReadAsStringAsync());
        Assert.Single(json.RootElement.GetProperty("items").EnumerateArray());
        var cursor=json.RootElement.GetProperty("nextCursor").GetString(); Assert.NotNull(cursor);
        using var next=await List(tenant,"?limit=1&cursor="+Uri.EscapeDataString(cursor));
        Assert.Equal(HttpStatusCode.OK,next.StatusCode);
        using var nextJson=JsonDocument.Parse(await next.Content.ReadAsStringAsync());
        Assert.Single(nextJson.RootElement.GetProperty("items").EnumerateArray());
        Assert.NotEqual(json.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid(),nextJson.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid());
        using var cross=await List(other,"?limit=1&cursor="+Uri.EscapeDataString(cursor),"other");
        Assert.Equal(HttpStatusCode.BadRequest,cross.StatusCode);
        using var empty=await List(other,subject:"other");
        Assert.Equal(HttpStatusCode.OK,empty.StatusCode);
        using var emptyJson=JsonDocument.Parse(await empty.Content.ReadAsStringAsync());
        Assert.Empty(emptyJson.RootElement.GetProperty("items").EnumerateArray());
        using var invalid=await List(tenant,"?limit=0"); Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);
        using var duplicate=await List(tenant,"?limit=1&limit=2"); Assert.Equal(HttpStatusCode.BadRequest,duplicate.StatusCode);
        using var tampered=await List(tenant,"?cursor="+Uri.EscapeDataString(cursor[..^1]+(cursor[^1]=='A' ? 'B' : 'A'))); Assert.Equal(HttpStatusCode.BadRequest,tampered.StatusCode);
        using var denied=await List(tenant,subject:"agent"); Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);
    }

    [Fact]
    public async Task Readiness_rejects_missing_primary_issuer_binding_index()
    {
        await Execute("DROP INDEX platform.installation_issuer_primary");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }

    [Fact]
    public async Task Readiness_rejects_unsafe_or_missing_manifest_summary_function()
    {
        await Execute("GRANT EXECUTE ON FUNCTION platform.installation_disable_pending(uuid,uuid) TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Execute("REVOKE EXECUTE ON FUNCTION platform.installation_disable_pending(uuid,uuid) FROM PUBLIC");
        await Execute("ALTER TABLE platform.installation_uninstall_requests NO FORCE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Execute("ALTER TABLE platform.installation_uninstall_requests FORCE ROW LEVEL SECURITY");
        await Execute("GRANT EXECUTE ON FUNCTION platform.request_installation_uninstall(uuid,uuid,text,text,bigint,uuid) TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Execute("REVOKE EXECUTE ON FUNCTION platform.request_installation_uninstall(uuid,uuid,text,text,bigint,uuid) FROM PUBLIC");
        await Execute("GRANT EXECUTE ON FUNCTION platform.finish_installation_disable(uuid,uuid,bigint) TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Execute("REVOKE EXECUTE ON FUNCTION platform.finish_installation_disable(uuid,uuid,bigint) FROM PUBLIC");
        await Execute("GRANT EXECUTE ON FUNCTION platform.get_disable_issuer_secret(uuid,uuid,bigint) TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Execute("REVOKE EXECUTE ON FUNCTION platform.get_disable_issuer_secret(uuid,uuid,bigint) FROM PUBLIC");
        await Execute("GRANT EXECUTE ON FUNCTION platform.advance_disable_issuer_secret(uuid,uuid,bigint,uuid,text,text) TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Execute("REVOKE EXECUTE ON FUNCTION platform.advance_disable_issuer_secret(uuid,uuid,bigint,uuid,text,text) FROM PUBLIC");
        await Execute("ALTER TABLE platform.installation_issuer_bindings NO FORCE ROW LEVEL SECURITY");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Execute("ALTER TABLE platform.installation_issuer_bindings FORCE ROW LEVEL SECURITY");
        await Execute("GRANT EXECUTE ON FUNCTION platform.register_installation_issuer_binding(uuid,uuid,uuid,uuid,bigint,text,text,text,text,text,uuid,uuid) TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Execute("REVOKE EXECUTE ON FUNCTION platform.register_installation_issuer_binding(uuid,uuid,uuid,uuid,bigint,text,text,text,text,text,uuid,uuid) FROM PUBLIC");
        await Execute("ALTER TABLE platform.installations DISABLE TRIGGER fence_installation_disable_pending");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Execute("ALTER TABLE platform.installations ENABLE ALWAYS TRIGGER fence_installation_disable_pending");
        await Execute("GRANT EXECUTE ON FUNCTION platform.begin_installation_disable(uuid,uuid,text,text,bigint,uuid) TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Execute("REVOKE EXECUTE ON FUNCTION platform.begin_installation_disable(uuid,uuid,text,text,bigint,uuid) FROM PUBLIC");
        await Execute("GRANT EXECUTE ON FUNCTION platform.get_installation_granted_scopes(uuid,uuid) TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Execute("REVOKE EXECUTE ON FUNCTION platform.get_installation_granted_scopes(uuid,uuid) FROM PUBLIC");
        await Execute("GRANT EXECUTE ON FUNCTION platform.get_installation_schema_summary(uuid,uuid) TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Execute("REVOKE EXECUTE ON FUNCTION platform.get_installation_schema_summary(uuid,uuid) FROM PUBLIC");
        await Execute("GRANT EXECUTE ON FUNCTION platform.get_installation_manifest_summary(uuid,uuid) TO PUBLIC");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
        await Execute("REVOKE EXECUTE ON FUNCTION platform.get_installation_manifest_summary(uuid,uuid) FROM PUBLIC");
        await Execute("DROP FUNCTION platform.get_installation_manifest_summary(uuid,uuid)");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner, db.ApplicationRole, default, requireContactSchema:true));
    }

    [Fact]
    public async Task Verified_manifest_status_exposes_only_consent_metadata_and_hides_raw_artifacts()
    {
        using var accepted = await Post("{\"manifestUrl\":\"https://example.test/a\"}");
        using var receipt = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
        var id = receipt.RootElement.GetProperty("installationId").GetGuid();
        await Execute("SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        await Execute("UPDATE platform.installations SET phase='awaiting_egress_consent',revision=2 WHERE id=$1", id);
        using var missing = await Get(id, tenant);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, missing.StatusCode);
        await Execute("INSERT INTO platform.installation_manifest_snapshots(tenant_id,installation_id,manifest_bytes,manifest_hash,module_id,version,requested_scopes,requested_origins,schema_origins,trust_revision,sidecar_bytes,sidecar_hash,publisher_key_id,sidecar_url) VALUES($1,$2,convert_to('raw-private-fixture','UTF8'),repeat('a',64),'com.example.demo','1.0.0',ARRAY['demo.read'],ARRAY['https://example.test','https://schemas.test'],ARRAY['https://schemas.test'],1,convert_to('sidecar-private-fixture','UTF8'),encode(sha256(convert_to('sidecar-private-fixture','UTF8')),'hex'),'key-1','https://example.test/a.sig.json')", tenant, id);
        using var status = await Get(id, tenant);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Equal("\"v2\"", status.Headers.ETag?.ToString());
        var body = await status.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private-fixture", body);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("awaiting_egress_consent", json.RootElement.GetProperty("phase").GetString());
        Assert.Equal("com.example.demo", json.RootElement.GetProperty("moduleId").GetString());
        Assert.Equal("1.0.0", json.RootElement.GetProperty("version").GetString());
        Assert.Equal("https://schemas.test", json.RootElement.GetProperty("requestedSchemaOrigins")[0].GetString());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("lastHealthAt").ValueKind);
        Assert.False(json.RootElement.TryGetProperty("schemas", out _));
        using var cross = await Get(id, other, "other");
        Assert.Equal(HttpStatusCode.NotFound, cross.StatusCode);
        await Execute("UPDATE platform.installations SET phase='fetching_schemas' WHERE id=$1", id);
        using var fetching = await Get(id, tenant);
        Assert.Equal(HttpStatusCode.OK, fetching.StatusCode);
        using var fetchingJson = JsonDocument.Parse(await fetching.Content.ReadAsStringAsync());
        Assert.False(fetchingJson.RootElement.TryGetProperty("schemas", out _));
        await Execute("UPDATE platform.installations SET phase='pending_approval',revision=3 WHERE id=$1",id);
        using var missingSchemas=await Get(id,tenant);
        Assert.Equal(HttpStatusCode.ServiceUnavailable,missingSchemas.StatusCode);
        await Execute("INSERT INTO platform.installation_schema_snapshots(tenant_id,installation_id,ordinal,uri,version,sha256,bytes) VALUES($1,$2,0,'https://schemas.test/input.json','1',encode(sha256(convert_to('{}','UTF8')),'hex'),convert_to('{}','UTF8'))",tenant,id);
        await Execute("UPDATE platform.installation_manifest_snapshots SET schemas_verified=true WHERE tenant_id=$1 AND installation_id=$2",tenant,id);
        using var approval=await Get(id,tenant);
        Assert.Equal(HttpStatusCode.OK,approval.StatusCode);
        Assert.Equal("\"v3\"",approval.Headers.ETag?.ToString());
        var approvalBody=await approval.Content.ReadAsStringAsync();
        Assert.DoesNotContain("raw-private-fixture",approvalBody);
        using var approvalJson=JsonDocument.Parse(approvalBody);
        Assert.Equal("pending_approval",approvalJson.RootElement.GetProperty("phase").GetString());
        Assert.Equal("https://schemas.test/input.json",approvalJson.RootElement.GetProperty("schemas")[0].GetProperty("uri").GetString());
        using var approvalList=await List(tenant);
        Assert.Equal(HttpStatusCode.OK,approvalList.StatusCode);
        var approvalListBody=await approvalList.Content.ReadAsStringAsync();
        Assert.DoesNotContain("raw-private-fixture",approvalListBody);
        using var approvalListJson=JsonDocument.Parse(approvalListBody);
        Assert.Equal("https://schemas.test/input.json",approvalListJson.RootElement.GetProperty("items")[0].GetProperty("schemas")[0].GetProperty("uri").GetString());
        using var approvalCross=await Get(id,other,"other");
        Assert.Equal(HttpStatusCode.NotFound,approvalCross.StatusCode);
        await Execute("UPDATE platform.installations SET phase='activating',revision=4 WHERE id=$1",id);
        using var activating=await Get(id,tenant);
        Assert.Equal(HttpStatusCode.OK,activating.StatusCode);
        using var activatingJson=JsonDocument.Parse(await activating.Content.ReadAsStringAsync());
        Assert.Equal("activating",activatingJson.RootElement.GetProperty("phase").GetString());
        Assert.Equal("https://schemas.test/input.json",activatingJson.RootElement.GetProperty("schemas")[0].GetProperty("uri").GetString());
        using var activatingList=await List(tenant);
        Assert.Equal(HttpStatusCode.OK,activatingList.StatusCode);
        await Execute("UPDATE platform.installations SET phase='disabled',revision=5 WHERE id=$1",id);
        using var disabled=await Get(id,tenant);
        Assert.Equal(HttpStatusCode.OK,disabled.StatusCode);
        using var disabledJson=JsonDocument.Parse(await disabled.Content.ReadAsStringAsync());
        Assert.Equal("disabled",disabledJson.RootElement.GetProperty("phase").GetString());
        Assert.Equal(JsonValueKind.Null,disabledJson.RootElement.GetProperty("lastHealthAt").ValueKind);
        using var disabledList=await List(tenant);
        Assert.Equal(HttpStatusCode.OK,disabledList.StatusCode);
        var generation=Guid.NewGuid();
        await Execute("INSERT INTO platform.installation_approvals(tenant_id,installation_id,approval_revision,manifest_hash,schema_hashes,granted_scopes,approved_origins,trust_revision,actor_issuer,actor_subject,correlation_id) VALUES($1,$2,3,repeat('a',64),ARRAY[]::text[],ARRAY['demo.read'],ARRAY['https://example.test'],1,'issuer','subject',$3)",tenant,id,Guid.NewGuid());
        await Execute("INSERT INTO platform.installation_credential_intents(tenant_id,operation_id,installation_id,work_id,approval_revision,generation_id,purpose,binding_fingerprint,actor_issuer,actor_subject,correlation_id,state,vault_version) SELECT $1,$3,$2,w.id,3,$4,'challenge',repeat('a',64),'issuer','subject',$5,'stored',1 FROM platform.installation_work w WHERE w.tenant_id=$1 AND w.installation_id=$2",tenant,id,Guid.NewGuid(),generation,Guid.NewGuid());
        await Execute("UPDATE platform.installations SET phase='active',revision=6,active_generation_id=$2,last_health_at=clock_timestamp() WHERE id=$1",id,generation);
        var wrongGeneration=await Assert.ThrowsAsync<PostgresException>(() => Execute("UPDATE platform.installations SET active_generation_id=$2 WHERE id=$1",id,Guid.NewGuid()));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation,wrongGeneration.SqlState);
        using var active=await Get(id,tenant);
        Assert.Equal(HttpStatusCode.OK,active.StatusCode);
        using var activeJson=JsonDocument.Parse(await active.Content.ReadAsStringAsync());
        Assert.Equal("active",activeJson.RootElement.GetProperty("phase").GetString());
        Assert.Equal(JsonValueKind.String,activeJson.RootElement.GetProperty("lastHealthAt").ValueKind);
        Assert.Equal("demo.read",activeJson.RootElement.GetProperty("grantedScopes")[0].GetString());
        using var activeList=await List(tenant);
        Assert.Equal(HttpStatusCode.OK,activeList.StatusCode);
        using var activeListJson=JsonDocument.Parse(await activeList.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.String,activeListJson.RootElement.GetProperty("items")[0].GetProperty("lastHealthAt").ValueKind);
        Assert.Equal("demo.read",activeListJson.RootElement.GetProperty("items")[0].GetProperty("grantedScopes")[0].GetString());
        var issuerClient=Guid.NewGuid(); var credentialOperation=Assert.IsType<Guid>(await Execute("SELECT operation_id FROM platform.installation_credential_intents WHERE tenant_id=$1 AND installation_id=$2",tenant,id));
        await Execute("INSERT INTO platform.installation_issuer_bindings(tenant_id,installation_id,approval_revision,generation_id,receiver_id,receiver_revision,issuer,client_id,audience,admin_origin,realm,client_uuid,correlation_id) VALUES($1,$2,3,$3,$4,1,'https://issuer.example/realms/fixture','fixture-client','fixture-audience','https://issuer.example','fixture',$5,$6)",tenant,id,generation,Guid.NewGuid(),issuerClient,Guid.NewGuid());
        using var activeCross=await Get(id,other,"other"); Assert.Equal(HttpStatusCode.NotFound,activeCross.StatusCode);
        Assert.Equal("not_found",await Execute("SELECT platform.begin_installation_disable($1,$2,$3,'agent',6,$4)",tenant,id,issuer.Issuer.AbsoluteUri,Guid.NewGuid()));
        Assert.Equal("not_found",await Execute("SELECT platform.begin_installation_disable($1,$2,$3,'other',6,$4)",other,id,issuer.Issuer.AbsoluteUri,Guid.NewGuid()));
        Assert.Equal("stale",await Execute("SELECT platform.begin_installation_disable($1,$2,$3,'admin',5,$4)",tenant,id,issuer.Issuer.AbsoluteUri,Guid.NewGuid()));
        await Execute("CREATE FUNCTION audit.test_disable_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.action='installation.disable_requested' THEN RAISE EXCEPTION 'injected'; END IF; RETURN NEW; END $$");
        await Execute("CREATE TRIGGER test_disable_failure BEFORE INSERT ON audit.entries FOR EACH ROW EXECUTE FUNCTION audit.test_disable_failure()");
        await Assert.ThrowsAsync<PostgresException>(() => Execute("SELECT platform.begin_installation_disable($1,$2,$3,'admin',6,$4)",tenant,id,issuer.Issuer.AbsoluteUri,Guid.NewGuid()));
        Assert.Equal("active",await Execute("SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,id));
        await Execute("DROP TRIGGER test_disable_failure ON audit.entries"); await Execute("DROP FUNCTION audit.test_disable_failure()");
        await using (var first=new NpgsqlConnection(db.MigrationConnectionString))
        await using (var second=new NpgsqlConnection(db.MigrationConnectionString))
        await using (var third=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await first.OpenAsync(); await second.OpenAsync(); await third.OpenAsync();
            foreach (var session in new[] { first,second,third })
            {
                await using var selectTenant=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,false)",session);
                selectTenant.Parameters.AddWithValue(tenant.ToString());
                await selectTenant.ExecuteNonQueryAsync();
            }
            await using var tx=await first.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            async Task<object?> Begin(NpgsqlConnection connection,NpgsqlTransaction? transaction)
            {
                await using var command=new NpgsqlCommand("SELECT platform.begin_installation_disable($1,$2,$3,'admin',6,$4)",connection,transaction);
                command.Parameters.AddWithValue(tenant); command.Parameters.AddWithValue(id); command.Parameters.AddWithValue(issuer.Issuer.AbsoluteUri); command.Parameters.AddWithValue(Guid.NewGuid());
                return await command.ExecuteScalarAsync();
            }
            Assert.Equal("pending",await Begin(first,tx)); var concurrent=Begin(second,null);
            async Task Reactivate()
            {
                await using var command=new NpgsqlCommand("UPDATE platform.installations SET phase='active' WHERE tenant_id=$1 AND id=$2",third);
                command.Parameters.AddWithValue(tenant); command.Parameters.AddWithValue(id); await command.ExecuteNonQueryAsync();
            }
            var reactivation=Reactivate();
            Assert.NotSame(concurrent,await Task.WhenAny(concurrent,Task.Delay(200))); Assert.False(reactivation.IsCompleted); await tx.CommitAsync();
            Assert.Equal("pending",await concurrent.WaitAsync(TimeSpan.FromSeconds(5)));
            var race=await Assert.ThrowsAsync<PostgresException>(async () => await reactivation.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(PostgresErrorCodes.CheckViolation,race.SqlState);
        }
        Assert.Equal("pending",await Execute("SELECT platform.begin_installation_disable($1,$2,$3,'admin',6,$4)",tenant,id,issuer.Issuer.AbsoluteUri,Guid.NewGuid()));
        Assert.Equal("disabled",await Execute("SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,id));
        async Task<HttpResponseMessage> PatchDisable()
        {
            using var request=new HttpRequestMessage(HttpMethod.Patch,$"/api/v1/integrations/installations/{id:D}");
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject="admin",Scope="integrations.install" }));
            request.Headers.Add("X-Tenant-Id",tenant.ToString()); request.Headers.TryAddWithoutValidation("If-Match","\"v6\"");
            request.Content=new StringContent("{\"state\":\"disabled\"}",Encoding.UTF8,"application/json"); return await client.SendAsync(request);
        }
        using (var pending=await PatchDisable()) Assert.Equal(HttpStatusCode.ServiceUnavailable,pending.StatusCode);
        Assert.Equal(id,await Execute("SELECT installation_id FROM platform.peek_installation_disable($1)",tenant));
        Assert.Null(await Execute("SELECT installation_id FROM platform.peek_installation_disable($1)",other));
        Assert.Equal(1L,await Execute("SELECT count(*) FROM platform.list_installation_disable_tenants(NULL,100) WHERE tenant_id=$1",tenant));
        Assert.Equal(1L,await Execute("SELECT count(*) FROM platform.installation_disable_intents WHERE tenant_id=$1 AND installation_id=$2",tenant,id));
        Assert.Equal(1L,await Execute("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.disable_requested'",tenant,id));
        var blockedReactivation=await Assert.ThrowsAsync<PostgresException>(() => Execute("UPDATE platform.installations SET phase='active' WHERE tenant_id=$1 AND id=$2",tenant,id));
        Assert.Equal(PostgresErrorCodes.CheckViolation,blockedReactivation.SqlState);
        var blockedProvisioning=await Assert.ThrowsAsync<PostgresException>(() => Execute("UPDATE platform.installations SET phase='activating' WHERE tenant_id=$1 AND id=$2",tenant,id));
        Assert.Equal(PostgresErrorCodes.CheckViolation,blockedProvisioning.SqlState);
        await using (var vault=new VaultFixture())
        {
            await vault.StartAsync();
            using var secrets=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
            var result=await InstallationDisableWorker.RunAsync(owner,tenant,id,6,(_,_) => Task.FromResult(false),secrets,default);
            Assert.False(result);
            Assert.Equal(0L,await Execute("SELECT count(*) FROM platform.installation_disable_intents WHERE tenant_id=$1 AND installation_id=$2 AND (issuer_revoked_at IS NOT NULL OR vault_retired_at IS NOT NULL OR state='completed')",tenant,id));
            await Execute("UPDATE platform.installation_disable_intents SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND installation_id=$2",tenant,id);
        }
        var operation=Assert.IsType<Guid>(await Execute("SELECT operation_id FROM platform.claim_installation_disable($1,$2,6)",tenant,id));
        Assert.Null(await Execute("SELECT operation_id FROM platform.claim_installation_disable($1,$2,6)",tenant,id));
        var expiredClaim=Assert.IsType<long>(await Execute("SELECT claim_token FROM platform.installation_disable_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
        await Execute("UPDATE platform.installation_disable_intents SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND operation_id=$2",tenant,operation);
        Assert.Equal(operation,await Execute("SELECT operation_id FROM platform.claim_installation_disable($1,$2,6)",tenant,id));
        var claim=Assert.IsType<long>(await Execute("SELECT claim_token FROM platform.installation_disable_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,operation));
        Assert.True(claim>expiredClaim);
        Assert.Equal(false,await Execute("SELECT platform.mark_installation_issuer_revoked($1,$2,$3,$4)",tenant,operation,expiredClaim,issuerClient));
        Assert.Equal(false,await Execute("SELECT platform.finish_installation_disable($1,$2,$3)",tenant,operation,claim));
        Assert.Equal(false,await Execute("SELECT platform.mark_installation_issuer_revoked($1,$2,$3,$4)",tenant,operation,claim,Guid.NewGuid()));
        Assert.Equal(true,await Execute("SELECT platform.mark_installation_issuer_revoked($1,$2,$3,$4)",tenant,operation,claim,issuerClient));
        Assert.Equal(true,await Execute("SELECT platform.mark_installation_issuer_revoked($1,$2,$3,$4)",tenant,operation,claim,issuerClient));
        Assert.Equal(false,await Execute("SELECT platform.finish_installation_disable($1,$2,$3)",tenant,operation,claim));
        Assert.Equal(false,await Execute("SELECT platform.begin_installation_vault_disable($1,$2,$3,$4,$5)",tenant,operation,claim,credentialOperation,Guid.NewGuid()));
        Assert.Equal(false,await Execute("SELECT platform.begin_installation_vault_disable($1,$2,$3,$4,$5)",tenant,operation,claim,credentialOperation,generation));
        Assert.Equal(false,await Execute("SELECT platform.record_installation_vault_binding_verified($1,$2,$3,$4,$5,$6)",tenant,operation,claim,credentialOperation,generation,new string('b',64)));
        Assert.Equal(true,await Execute("SELECT platform.record_installation_vault_binding_verified($1,$2,$3,$4,$5,$6)",tenant,operation,claim,credentialOperation,generation,new string('a',64)));
        Assert.Equal(true,await Execute("SELECT platform.begin_installation_vault_disable($1,$2,$3,$4,$5)",tenant,operation,claim,credentialOperation,generation));
        Assert.Equal(true,await Execute("SELECT platform.begin_installation_vault_disable($1,$2,$3,$4,$5)",tenant,operation,claim,credentialOperation,generation));
        Assert.Equal(false,await Execute("SELECT platform.mark_installation_vault_retired($1,$2,$3,$4,$5)",tenant,operation,claim,credentialOperation,Guid.NewGuid()));
        Assert.Equal(true,await Execute("SELECT platform.mark_installation_vault_retired($1,$2,$3,$4,$5)",tenant,operation,claim,credentialOperation,generation));
        Assert.Equal(true,await Execute("SELECT platform.mark_installation_vault_retired($1,$2,$3,$4,$5)",tenant,operation,claim,credentialOperation,generation));
        Assert.Equal(true,await Execute("SELECT platform.finish_installation_disable($1,$2,$3)",tenant,operation,claim));
        using (var completed=await PatchDisable())
        {
            Assert.Equal(HttpStatusCode.OK,completed.StatusCode); Assert.Equal("\"v7\"",completed.Headers.ETag?.ToString());
            using var completedJson=JsonDocument.Parse(await completed.Content.ReadAsStringAsync());
            Assert.Equal("disabled",completedJson.RootElement.GetProperty("phase").GetString());
        }
        await Execute("UPDATE platform.installations SET revision=revision+1 WHERE tenant_id=$1 AND id=$2",tenant,id);
        Assert.Equal("stale",await Execute("SELECT platform.begin_installation_disable($1,$2,$3,'admin',6,$4)",tenant,id,issuer.Issuer.AbsoluteUri,Guid.NewGuid()));
        await Execute("UPDATE platform.installations SET phase='pending_approval',revision=3,active_generation_id=NULL,last_health_at=NULL WHERE id=$1",id);
        await Execute("DELETE FROM platform.installation_schema_snapshots WHERE tenant_id=$1 AND installation_id=$2",tenant,id);
        using var empty=await Get(id,tenant);
        Assert.Equal(HttpStatusCode.OK,empty.StatusCode);
        using var emptyJson=JsonDocument.Parse(await empty.Content.ReadAsStringAsync());
        Assert.Equal(0,emptyJson.RootElement.GetProperty("schemas").GetArrayLength());
        await Execute("UPDATE platform.installations SET phase='uninstalled' WHERE id=$1", id);
        using var tombstone = await Get(id, tenant);
        Assert.Equal(HttpStatusCode.OK,tombstone.StatusCode);
        using var tombstoneJson=JsonDocument.Parse(await tombstone.Content.ReadAsStringAsync());
        Assert.True(tombstoneJson.RootElement.GetProperty("schemasVerified").GetBoolean());
        Assert.Equal(0,tombstoneJson.RootElement.GetProperty("schemas").GetArrayLength());
        await Execute("UPDATE platform.installation_manifest_snapshots SET schemas_verified=false WHERE tenant_id=$1 AND installation_id=$2",tenant,id);
        using var unverified=await Get(id,tenant);
        Assert.Equal(HttpStatusCode.OK,unverified.StatusCode);
        using var unverifiedJson=JsonDocument.Parse(await unverified.Content.ReadAsStringAsync());
        Assert.False(unverifiedJson.RootElement.GetProperty("schemasVerified").GetBoolean());
        Assert.False(unverifiedJson.RootElement.TryGetProperty("schemas",out _));
        await Execute("UPDATE platform.installations SET phase='failed',failure_reason='INSTALL_MANIFEST_INVALID',failure_retryable=false WHERE id=$1",id);
        using var failed=await Get(id,tenant);
        Assert.Equal(HttpStatusCode.OK,failed.StatusCode);
        using var failedJson=JsonDocument.Parse(await failed.Content.ReadAsStringAsync());
        Assert.Equal("INSTALL_MANIFEST_INVALID",failedJson.RootElement.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disable_worker_retires_real_vault_generation_after_issuer_confirmation(bool directUninstall)
    {
        using var accepted=await Post("{\"manifestUrl\":\"https://example.test/a\"}");
        using var receipt=JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
        var id=receipt.RootElement.GetProperty("installationId").GetGuid();
        var generation=Guid.NewGuid(); var credential=Guid.NewGuid(); var clientId=Guid.NewGuid();
        var issuerClientName=KeycloakClientProvision.ClientIdFor(id,generation,"https://example.test");
        var issuerBuilder=WebApplication.CreateBuilder(); issuerBuilder.Logging.ClearProviders();
        issuerBuilder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback,0));
        await using var issuerServer=issuerBuilder.Build(); var enabled=true; var issuerWrites=0;
        issuerServer.Run(async context => {
            if (context.Request.Path!=$"/admin/realms/fixture/clients/{clientId:D}") { context.Response.StatusCode=404; return; }
            if (context.Request.Method=="PUT") { Interlocked.Increment(ref issuerWrites); enabled=false; context.Abort(); return; }
            context.Response.ContentType="application/json";
            await context.Response.WriteAsync($"{{\"id\":\"{clientId:D}\",\"clientId\":\"{issuerClientName}\",\"enabled\":{enabled.ToString().ToLowerInvariant()}}}");
        });
        await issuerServer.StartAsync(); var issuerOrigin=issuerServer.Urls.Single();
        using var issuerClient=KeycloakClientDisable.CreateLoopbackFixture(new Uri(issuerOrigin+"/"));
        await using var vault=new VaultFixture(); await vault.StartAsync();
        using var adminSecrets=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
        var sourcePin=await adminSecrets.ReadProviderPinAsync(default);
        await Execute("SELECT set_config('crm.tenant_id',$1,false)",tenant.ToString());
        await Execute("INSERT INTO platform.installation_manifest_snapshots(tenant_id,installation_id,manifest_bytes,manifest_hash,module_id,version,requested_scopes,requested_origins,schema_origins,trust_revision,sidecar_bytes,sidecar_hash,publisher_key_id,sidecar_url) VALUES($1,$2,convert_to('fixture','UTF8'),repeat('a',64),'com.example.demo','1.0.0',ARRAY['demo.read'],ARRAY['https://example.test'],ARRAY[]::text[],1,convert_to('sidecar','UTF8'),encode(sha256(convert_to('sidecar','UTF8')),'hex'),'key-1','https://example.test/a.sig.json')",tenant,id);
        await Execute("INSERT INTO platform.installation_schema_snapshots(tenant_id,installation_id,ordinal,uri,version,sha256,bytes) VALUES($1,$2,0,'https://example.test/schema.json','1',encode(sha256(convert_to('{}','UTF8')),'hex'),convert_to('{}','UTF8'))",tenant,id);
        await Execute("UPDATE platform.installation_manifest_snapshots SET schemas_verified=true WHERE tenant_id=$1 AND installation_id=$2",tenant,id);
        await Execute("INSERT INTO platform.installation_approvals(tenant_id,installation_id,approval_revision,manifest_hash,schema_hashes,granted_scopes,approved_origins,trust_revision,actor_issuer,actor_subject,correlation_id) VALUES($1,$2,3,repeat('a',64),ARRAY[]::text[],ARRAY['demo.read'],ARRAY['https://example.test'],1,'issuer','subject',$3)",tenant,id,Guid.NewGuid());
        await Execute("INSERT INTO platform.installation_credential_intents(tenant_id,operation_id,installation_id,work_id,approval_revision,generation_id,purpose,binding_fingerprint,actor_issuer,actor_subject,correlation_id,state,vault_version,vault_provider_pin) SELECT $1,$3,$2,w.id,3,$4,'challenge',repeat('a',64),'issuer','subject',$5,'stored',1,$6 FROM platform.installation_work w WHERE w.tenant_id=$1 AND w.installation_id=$2",tenant,id,credential,generation,Guid.NewGuid(),sourcePin);
        await Execute("INSERT INTO platform.installation_issuer_provision_intents(tenant_id,installation_id,work_id,challenge_operation_id,operation_id,generation_id,approval_revision,actor_issuer,actor_subject,binding_fingerprint,admin_origin,realm,audience,gate_audience,scopes,correlation_id,state,vault_provider_pin) SELECT $1,$2,w.id,$3,$4,$5,3,'issuer','subject',repeat('b',64),$7,'fixture','https://example.test','gate',ARRAY['demo.read'],$6,'client_disabled',$8 FROM platform.installation_work w WHERE w.tenant_id=$1 AND w.installation_id=$2",tenant,id,credential,clientId,generation,Guid.NewGuid(),issuerOrigin,sourcePin);
        await Execute("UPDATE platform.installations SET phase='active',revision=6,active_approval_revision=3,active_generation_id=$2,last_health_at=clock_timestamp() WHERE id=$1",id,generation);
        await Execute("INSERT INTO platform.installation_issuer_bindings(tenant_id,installation_id,approval_revision,generation_id,receiver_id,receiver_revision,issuer,client_id,audience,admin_origin,realm,client_uuid,correlation_id) VALUES($1,$2,3,$3,$4,1,$7,$9,'fixture-audience',$8,'fixture',$5,$6)",tenant,id,generation,Guid.NewGuid(),clientId,Guid.NewGuid(),issuerOrigin+"/realms/fixture",issuerOrigin,issuerClientName);
        async Task<HttpResponseMessage> Change(Guid selected,string subject,string body,string? match)
        {
            using var request=new HttpRequestMessage(HttpMethod.Patch,$"/api/v1/integrations/installations/{id:D}");
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject=subject,Scope="integrations.install" }));
            request.Headers.Add("X-Tenant-Id",selected.ToString()); if (match is not null) request.Headers.TryAddWithoutValidation("If-Match",match);
            request.Content=new StringContent(body,Encoding.UTF8,"application/json"); return await client.SendAsync(request);
        }
        using (var missing=await Change(tenant,"admin","{\"state\":\"disabled\"}",null)) Assert.Equal((HttpStatusCode)428,missing.StatusCode);
        using (var invalid=await Change(tenant,"admin","{\"state\":\"disabled\",\"state\":\"disabled\"}","\"v6\"")) Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);
        using (var stale=await Change(tenant,"admin","{\"state\":\"disabled\"}","\"v5\"")) Assert.Equal(HttpStatusCode.PreconditionFailed,stale.StatusCode);
        using (var activate=await Change(tenant,"admin","{\"state\":\"active\"}","\"v6\"")) Assert.Equal(HttpStatusCode.Conflict,activate.StatusCode);
        using (var cross=await Change(other,"other","{\"state\":\"disabled\"}","\"v6\"")) Assert.Equal(HttpStatusCode.NotFound,cross.StatusCode);
        using (var agent=await Change(tenant,"agent","{\"state\":\"disabled\"}","\"v6\"")) Assert.Equal(HttpStatusCode.Forbidden,agent.StatusCode);
        async Task<HttpResponseMessage> Delete(string revision)
        {
            using var request=new HttpRequestMessage(HttpMethod.Delete,$"/api/v1/integrations/installations/{id:D}");
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject="admin",Scope="integrations.install" }));
            request.Headers.Add("X-Tenant-Id",tenant.ToString()); request.Headers.TryAddWithoutValidation("If-Match",revision);
            return await client.SendAsync(request);
        }
        if (directUninstall)
        {
            await Execute("CREATE FUNCTION audit.test_uninstall_request_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.action='installation.uninstall_requested' THEN RAISE EXCEPTION 'injected'; END IF; RETURN NEW; END $$");
            await Execute("CREATE TRIGGER test_uninstall_request_failure BEFORE INSERT ON audit.entries FOR EACH ROW EXECUTE FUNCTION audit.test_uninstall_request_failure()");
            using (var failedRequest=await Delete("\"v6\"")) Assert.Equal(HttpStatusCode.ServiceUnavailable,failedRequest.StatusCode);
            Assert.Equal("active",await Execute("SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,id));
            Assert.Equal(0L,await Execute("SELECT count(*) FROM platform.installation_uninstall_requests WHERE tenant_id=$1 AND installation_id=$2",tenant,id));
            await Execute("DROP TRIGGER test_uninstall_request_failure ON audit.entries"); await Execute("DROP FUNCTION audit.test_uninstall_request_failure()");
        }
        using (var pending=directUninstall ? await Delete("\"v6\"") : await Change(tenant,"admin","{\"state\":\"disabled\"}","\"v6\""))
            Assert.Equal(HttpStatusCode.ServiceUnavailable,pending.StatusCode);
        Assert.Equal("disabled",await Execute("SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,id));
        using (var retry=await Delete("\"v6\"")) Assert.Equal(directUninstall ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.PreconditionFailed,retry.StatusCode);
        Assert.Equal(directUninstall ? 1L : 0L,await Execute("SELECT count(*) FROM platform.installation_uninstall_requests WHERE tenant_id=$1 AND installation_id=$2",tenant,id));
        Assert.Equal(directUninstall ? 1L : 0L,await Execute("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.uninstall_requested'",tenant,id));
        using (var pendingGet=await Get(id,tenant)) Assert.Equal(HttpStatusCode.ServiceUnavailable,pendingGet.StatusCode);
        using (var pendingList=await List(tenant)) Assert.Equal(HttpStatusCode.ServiceUnavailable,pendingList.StatusCode);
        using (var blocked=await Delete("\"v7\"")) Assert.Equal(HttpStatusCode.Conflict,blocked.StatusCode);
        var workerRole="disable_"+Guid.NewGuid().ToString("N"); var workerPassword=Guid.NewGuid().ToString("N");
        await using var dbAdmin=new NpgsqlConnection(db.AdminConnectionString); await dbAdmin.OpenAsync();
        await using (var createRole=new NpgsqlCommand($"CREATE ROLE {PostgresFixture.Quote(workerRole)} LOGIN PASSWORD '{workerPassword}' NOSUPERUSER NOBYPASSRLS; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(workerRole)}",dbAdmin)) await createRole.ExecuteNonQueryAsync();
        var provision=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--installation-disable-role",workerRole]);
        Assert.Equal(0,provision.ExitCode);
        var unsafeProvision=await MigratorProcess.RunAsync(db.MigrationConnectionString,db.ApplicationRole,arguments:["--installation-disable-role",db.ApplicationRole]);
        Assert.NotEqual(0,unsafeProvision.ExitCode);
        var workerConnection=new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username=workerRole,Password=workerPassword,Pooling=false };
        await using var workerDb=new NpgsqlConnection(workerConnection.ConnectionString); await workerDb.OpenAsync();
        await DatabaseRoleGrants.ValidateInstallationDisableRuntimeSelfAsync(workerDb,workerRole,db.ApplicationRole,default);
        await using (var denied=new NpgsqlCommand("SELECT count(*) FROM platform.installations",workerDb))
            await Assert.ThrowsAsync<PostgresException>(() => denied.ExecuteScalarAsync());
        await using (var grant=new NpgsqlCommand($"GRANT SELECT ON platform.installations TO {PostgresFixture.Quote(workerRole)}",dbAdmin)) await grant.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateInstallationDisableRuntimeSelfAsync(workerDb,workerRole,db.ApplicationRole,default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => InstallationDisableWorker.RunAuthorizedAsync(workerDb,workerRole,db.ApplicationRole,tenant,id,6,(_,_) => Task.FromResult(true),null!,() => true,default));
        await using (var revoke=new NpgsqlCommand($"REVOKE SELECT ON platform.installations FROM {PostgresFixture.Quote(workerRole)}",dbAdmin)) await revoke.ExecuteNonQueryAsync();
        await DatabaseRoleGrants.ValidateInstallationDisableRuntimeSelfAsync(workerDb,workerRole,db.ApplicationRole,default);
        var page=await InstallationDisableScan.ReadPageAsync(workerDb,workerRole,db.ApplicationRole,null,100,default);
        var item=Assert.Single(page.Items);
        Assert.Equal(tenant,item.Tenant); Assert.Equal(id,item.Installation); Assert.Equal(6,item.Revision);
        Assert.Null(page.NextCursor);
        var workerVaultToken=await vault.CreateRetirementWorkerAsync();
        using var secrets=new VaultKv2SecretStore(vault.Endpoint,"fixture",workerVaultToken,allowInsecureLoopback:true);
        using var upstream=new HttpClient(new SocketsHttpHandler { UseProxy=false,AllowAutoRedirect=false }) { BaseAddress=vault.Endpoint };
        var proxyBuilder=WebApplication.CreateBuilder(); proxyBuilder.Logging.ClearProviders();
        proxyBuilder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback,0));
        await using var proxy=proxyBuilder.Build(); var dropped=0;
        proxy.Run(async context => {
            using var request=new HttpRequestMessage(new HttpMethod(context.Request.Method),context.Request.Path+context.Request.QueryString);
            request.Headers.TryAddWithoutValidation("X-Vault-Token",context.Request.Headers["X-Vault-Token"].ToArray());
            if (context.Request.ContentLength>0)
            {
                request.Content=new StreamContent(context.Request.Body);
                if (context.Request.ContentType is not null) request.Content.Headers.TryAddWithoutValidation("Content-Type",context.Request.ContentType);
            }
            using var response=await upstream.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,context.RequestAborted);
            if (context.Request.Path.Value!.Contains("/delete/",StringComparison.Ordinal)) { Interlocked.Increment(ref dropped); context.Abort(); return; }
            context.Response.StatusCode=(int)response.StatusCode;
            if (response.Content.Headers.ContentType is not null) context.Response.ContentType=response.Content.Headers.ContentType.ToString();
            await response.Content.CopyToAsync(context.Response.Body,context.RequestAborted);
        });
        await proxy.StartAsync();
        using var faultySecrets=new VaultKv2SecretStore(new Uri(proxy.Urls.Single()+"/"),"fixture",workerVaultToken,allowInsecureLoopback:true);
        var binding=new VaultSecretBinding(credential,generation,"challenge",new string('a',64));
        var issuerBinding=new VaultSecretBinding(clientId,generation,"issuer-client",new string('b',64));
        var key=RandomNumberGenerator.GetBytes(32); var issuerKey=RandomNumberGenerator.GetBytes(32);
        try
        {
            Assert.Equal(VaultCreateResult.Created,await adminSecrets.CreateAsync(binding,key,default));
            Assert.Equal(VaultCreateResult.Created,await adminSecrets.CreateAsync(issuerBinding,issuerKey,default));
            var profileFresh=true;
            Assert.False(await InstallationDisableWorker.RunAuthorizedAsync(workerDb,workerRole,db.ApplicationRole,tenant,id,6,(_,_) => { profileFresh=false; return Task.FromResult(true); },secrets,() => profileFresh,default));
            Assert.Equal(0L,await Execute("SELECT count(*) FROM platform.installation_disable_intents WHERE tenant_id=$1 AND installation_id=$2 AND issuer_revoked_at IS NOT NULL",tenant,id));
            await Execute("UPDATE platform.installation_disable_intents SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND installation_id=$2",tenant,id);
            var unsafeIssuerCalls=0;
            Assert.False(await InstallationDisableWorker.RunAuthorizedAsync(workerDb,workerRole,db.ApplicationRole,tenant,id,6,(_,_) => { unsafeIssuerCalls++; return Task.FromResult(true); },adminSecrets,() => true,default));
            Assert.Equal(0,unsafeIssuerCalls);
            await Execute("UPDATE platform.installation_disable_intents SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND installation_id=$2",tenant,id);
            var calls=0;
            async Task<bool> Disable(InstallationDisableIssuer target,CancellationToken ct)
            {
                calls++; Assert.Equal(clientId,target.ClientUuid); Assert.Equal(issuerClientName,target.ClientId);
                await using (var probe=await workerDb.BeginTransactionAsync(ct)) await probe.RollbackAsync(ct);
                return await InstallationDisableIssuerAdapter.DisableAsync(target,issuerOrigin,"fixture",issuerClient,"fixture.header.signature",ct);
            }
            var issuerError=await Assert.ThrowsAsync<KeycloakClientDisableException>(() => InstallationDisableWorker.RunAuthorizedAsync(workerDb,workerRole,db.ApplicationRole,tenant,id,6,Disable,secrets,() => true,default));
            Assert.Equal("INSTALL_ISSUER_UNAVAILABLE",issuerError.Reason); Assert.Equal(1,issuerWrites);
            Assert.Equal(0L,await Execute("SELECT count(*) FROM platform.installation_disable_intents WHERE tenant_id=$1 AND installation_id=$2 AND issuer_revoked_at IS NOT NULL",tenant,id));
            using (await secrets.ReadExactAsync(binding,1,default)) { }
            await Execute("UPDATE platform.installation_disable_intents SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND installation_id=$2",tenant,id);
            var error=await Assert.ThrowsAsync<VaultSecretException>(() => InstallationDisableWorker.RunAuthorizedAsync(workerDb,workerRole,db.ApplicationRole,tenant,id,6,Disable,faultySecrets,() => true,default));
            Assert.Equal("VAULT_RETIRE_UNKNOWN",error.Reason); Assert.Equal(1,dropped);
            Assert.Equal(3,calls); Assert.Equal(1,issuerWrites);
            var state=await Execute("SELECT state FROM platform.installation_disable_intents WHERE tenant_id=$1 AND installation_id=$2",tenant,id);
            Assert.Equal("revoking",state);
            var disableOperation=Assert.IsType<Guid>(await Execute("SELECT operation_id FROM platform.installation_disable_intents WHERE tenant_id=$1 AND installation_id=$2",tenant,id));
            var disableToken=Assert.IsType<long>(await Execute("SELECT claim_token FROM platform.installation_disable_intents WHERE tenant_id=$1 AND installation_id=$2",tenant,id));
            await Execute("UPDATE platform.installation_disable_intents SET vault_retired_at=clock_timestamp() WHERE tenant_id=$1 AND operation_id=$2",tenant,disableOperation);
            Assert.Equal(false,await Execute("SELECT platform.finish_installation_disable($1,$2,$3)",tenant,disableOperation,disableToken));
            await Execute("UPDATE platform.installation_disable_intents SET vault_retired_at=NULL WHERE tenant_id=$1 AND operation_id=$2",tenant,disableOperation);
            await Task.Delay(1200);
            await Execute("UPDATE platform.installation_disable_intents SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND installation_id=$2",tenant,id);
            var finished=false;
            try { finished=await InstallationDisableWorker.RunAuthorizedAsync(workerDb,workerRole,db.ApplicationRole,tenant,id,6,Disable,secrets,() => true,default); }
            catch (VaultSecretException transient) when (transient.Reason=="VAULT_RETIRE_UNKNOWN") { }
            if (!finished)
            {
                await Task.Delay(1200);
                await Execute("UPDATE platform.installation_disable_intents SET lease_until=clock_timestamp()-interval '1 second' WHERE tenant_id=$1 AND installation_id=$2",tenant,id);
                finished=await InstallationDisableWorker.RunAuthorizedAsync(workerDb,workerRole,db.ApplicationRole,tenant,id,6,Disable,secrets,() => true,default);
            }
            Assert.True(finished);
            Assert.Equal("completed",await Execute("SELECT state FROM platform.installation_disable_intents WHERE tenant_id=$1 AND installation_id=$2",tenant,id));
            Assert.Equal("vault_retired",await Execute("SELECT state FROM platform.installation_credential_intents WHERE tenant_id=$1 AND operation_id=$2",tenant,credential));
            await Assert.ThrowsAsync<VaultSecretException>(() => secrets.ReadExactAsync(binding,1,default));
            await Assert.ThrowsAsync<VaultSecretException>(() => secrets.ReadExactAsync(issuerBinding,1,default));
            if (!directUninstall)
            {
                using var completed=await Change(tenant,"admin","{\"state\":\"disabled\"}","\"v6\"");
                Assert.Equal(HttpStatusCode.OK,completed.StatusCode); Assert.Equal("\"v7\"",completed.Headers.ETag?.ToString());
            }
            using var uninstalled=await Delete(directUninstall ? "\"v6\"" : "\"v7\""); Assert.Equal(HttpStatusCode.NoContent,uninstalled.StatusCode);
            if (directUninstall) { using var retry=await Delete("\"v6\""); Assert.Equal(HttpStatusCode.NoContent,retry.StatusCode); }
            Assert.Equal("uninstalled",await Execute("SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,id));
            Assert.Equal(1L,await Execute("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='installation.uninstalled'",tenant,id));
            await using var migrationContext=new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
                p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable,PlatformDbContext.HistorySchema)).Options);
            await Assert.ThrowsAsync<PostgresException>(() => migrationContext.GetService<IMigrator>().MigrateAsync("20261128740000_InstallationDisableDiscovery"));
            Assert.Equal("uninstalled",await Execute("SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,id));
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(issuerKey); }
    }

    [Fact]
    public async Task Uninstall_pending_installation_checks_tenant_revision_and_audits_atomically()
    {
        using var created=await Post("{\"manifestUrl\":\"https://example.test/manifest.json\"}");
        using var receipt=JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id=receipt.RootElement.GetProperty("installationId").GetGuid();
        async Task<HttpResponseMessage> Delete(Guid selected,string subject,string? revision)
        {
            using var request=new HttpRequestMessage(HttpMethod.Delete,$"/api/v1/integrations/installations/{id:D}");
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject=subject,Scope="integrations.install" }));
            request.Headers.Add("X-Tenant-Id",selected.ToString());
            if (revision is not null) request.Headers.TryAddWithoutValidation("If-Match",revision);
            return await client.SendAsync(request);
        }
        using (var missing=await Delete(tenant,"admin",null)) Assert.Equal((HttpStatusCode)428,missing.StatusCode);
        using (var otherTenant=await Delete(other,"other","\"v1\"")) Assert.Equal(HttpStatusCode.NotFound,otherTenant.StatusCode);
        using (var stale=await Delete(tenant,"admin","\"v2\"")) Assert.Equal(HttpStatusCode.PreconditionFailed,stale.StatusCode);
        using (var denied=await Delete(tenant,"agent","\"v1\"")) Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);
        using (var success=await Delete(tenant,"admin","\"v1\"")) Assert.Equal(HttpStatusCode.NoContent,success.StatusCode);
        Assert.Equal("uninstalled",await Execute("SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,id));
        Assert.Equal(1L,await Execute("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.uninstalled' AND target_id=$2",tenant,id));
        Assert.Null(await Execute("SELECT work_id FROM platform.claim_installation_work($1)",tenant));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uninstall_fails_closed_on_existing_activation_or_audit_failure(bool auditFailure)
    {
        using var created=await Post("{\"manifestUrl\":\"https://example.test/manifest.json\"}");
        using var receipt=JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id=receipt.RootElement.GetProperty("installationId").GetGuid();
        if (auditFailure)
        {
            await Execute("CREATE FUNCTION audit.test_fail_uninstall() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.action='installation.uninstalled' THEN RAISE EXCEPTION 'injected'; END IF; RETURN NEW; END $$");
            await Execute("CREATE TRIGGER test_fail_uninstall BEFORE INSERT ON audit.entries FOR EACH ROW EXECUTE FUNCTION audit.test_fail_uninstall()");
        }
        else await Execute("UPDATE platform.installations SET phase='activating' WHERE tenant_id=$1 AND id=$2",tenant,id);
        using var request=new HttpRequestMessage(HttpMethod.Delete,$"/api/v1/integrations/installations/{id:D}");
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject="admin",Scope="integrations.install" }));
        request.Headers.Add("X-Tenant-Id",tenant.ToString()); request.Headers.TryAddWithoutValidation("If-Match","\"v1\"");
        using var response=await client.SendAsync(request);
        Assert.Equal(auditFailure ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Conflict,response.StatusCode);
        Assert.Equal(auditFailure ? "pending_manifest" : "activating",await Execute("SELECT phase FROM platform.installations WHERE tenant_id=$1 AND id=$2",tenant,id));
        Assert.Equal(0L,await Execute("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.uninstalled'",tenant));
    }

    [Fact]
    public async Task Accepted_receipt_is_stable_and_installation_work_and_audit_commit_once()
    {
        var key = Guid.NewGuid();
        using var first = await Post("{\"manifestUrl\":\"https://EXAMPLE.test:443/path%2Fmanifest\"}", key);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        using var firstJson = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var receipt = firstJson.RootElement.Clone();
        var id = receipt.GetProperty("installationId").GetGuid();
        Assert.Equal("accepted", receipt.GetProperty("status").GetString());
        Assert.Equal($"/api/v1/integrations/installations/{id:D}", receipt.GetProperty("statusUrl").GetString());
        Assert.Equal(receipt.GetProperty("statusUrl").GetString(), first.Headers.Location?.OriginalString);
        using var status = await Get(id, tenant);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Equal("\"v1\"", status.Headers.ETag?.ToString());
        using var statusJson = JsonDocument.Parse(await status.Content.ReadAsStringAsync());
        Assert.Equal(id, statusJson.RootElement.GetProperty("id").GetGuid());
        Assert.Equal("pending_manifest", statusJson.RootElement.GetProperty("phase").GetString());
        Assert.Equal(1, statusJson.RootElement.GetProperty("revision").GetInt32());
        using var crossTenant = await Get(id, other, "other");
        Assert.Equal(HttpStatusCode.NotFound, crossTenant.StatusCode);
        using var noScope = await Get(id, tenant, scope:"other");
        Assert.Equal(HttpStatusCode.Forbidden, noScope.StatusCode);
        using var retry = await Post("{\"manifestUrl\":\"https://example.test/path%2Fmanifest\"}", key);
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        using var retryJson = JsonDocument.Parse(await retry.Content.ReadAsStringAsync());
        Assert.Equal(receipt.ToString(), retryJson.RootElement.ToString());
        using var conflict = await Post("{\"manifestUrl\":\"https://example.test/other\"}", key);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        await Execute("SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        Assert.Equal(1L, await Execute("SELECT count(*) FROM platform.installations"));
        Assert.Equal(1L, await Execute("SELECT count(*) FROM platform.installation_work"));
        Assert.Equal(1L, await Execute("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.accepted'", tenant));
        await Execute("UPDATE platform.installations SET phase='failed' WHERE id=$1", id);
        using var failed = await Get(id, tenant);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        using var failedJson = JsonDocument.Parse(await failed.Content.ReadAsStringAsync());
        Assert.Equal("INSTALL_STATE_UNAVAILABLE", failedJson.RootElement.GetProperty("reasonToken").GetString());
        await Execute("UPDATE platform.installations SET failure_reason='INSTALL_FETCH_TIMEOUT',failure_retryable=true WHERE id=$1", id);
        using var knownFailure = await Get(id, tenant);
        Assert.Equal(HttpStatusCode.OK, knownFailure.StatusCode);
        using var knownJson = JsonDocument.Parse(await knownFailure.Content.ReadAsStringAsync());
        Assert.Equal("failed", knownJson.RootElement.GetProperty("phase").GetString());
        Assert.Equal("INSTALL_FETCH_TIMEOUT", knownJson.RootElement.GetProperty("reason").GetString());
        Assert.True(knownJson.RootElement.GetProperty("retryable").GetBoolean());
        Assert.Equal(receipt.GetProperty("correlationId").GetGuid(), knownJson.RootElement.GetProperty("correlationId").GetGuid());
        using var anonymous = await client.GetAsync($"/api/v1/integrations/installations/{id:D}");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task Invalid_scope_identity_tenant_and_inputs_fail_without_writes()
    {
        foreach (var response in new[] {
            await Post("{\"manifestUrl\":\"https://example.test/a\"}", scope: "other"),
            await Post("{\"manifestUrl\":\"https://example.test/a\"}", subject: "agent"),
            await Post("{\"manifestUrl\":\"https://example.test/a\"}", selected: other) })
        { using (response) Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode); }
        foreach (var response in new[] {
            await Post("{\"manifestUrl\":\"https://example.test/a\",\"tenantId\":\"x\"}"),
            await Post("{\"manifestUrl\":\"https://example.test/a\",\"manifestUrl\":\"https://example.test/b\"}"),
            await Post("{\"manifestUrl\":\"https://example.test/a?\"}"),
            await Post("{\"manifestUrl\":\"https://example.test/a\"}", duplicateKey:true) })
        { using (response) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode); }
        await Execute("SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        Assert.Equal(0L, await Execute("SELECT count(*) FROM platform.installations"));
        Assert.Equal(0L, await Execute("SELECT count(*) FROM platform.installation_work"));
        Assert.Equal(0L, await Execute("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.accepted'", tenant));
    }

    [Fact]
    public async Task Audit_failure_returns_503_and_leaves_no_partial_acceptance()
    {
        await Execute("CREATE FUNCTION audit.test_post_failure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.action='installation.accepted' THEN RAISE EXCEPTION 'injected'; END IF; RETURN NEW; END $$");
        await Execute("CREATE TRIGGER test_post_failure BEFORE INSERT ON audit.entries FOR EACH ROW EXECUTE FUNCTION audit.test_post_failure()");
        using var response = await Post("{\"manifestUrl\":\"https://example.test/a\"}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        await Execute("SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        Assert.Equal(0L, await Execute("SELECT count(*) FROM platform.installations"));
        Assert.Equal(0L, await Execute("SELECT count(*) FROM platform.installation_work"));
        Assert.Equal(0L, await Execute("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.accepted'", tenant));
    }

    [Fact]
    public async Task Unknown_commit_is_not_reported_as_acceptance()
    {
        await using var uncertainFactory = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IInstallationIssuerEvidence>(new VerifiedIssuer());
            services.AddSingleton<IInstallationAcceptanceStore>(new UnknownCommitStore());
        }));
        using var uncertainClient = uncertainFactory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/integrations/installations");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.IssueToken(new() { Subject="admin", Scope="integrations.install" }));
        request.Headers.Add("X-Tenant-Id", tenant.ToString());
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Content = new StringContent("{\"manifestUrl\":\"https://example.test/a\"}", Encoding.UTF8, "application/json");
        using var response = await uncertainClient.SendAsync(request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("INSTALL_COMMIT_UNKNOWN", json.RootElement.GetProperty("reasonToken").GetString());
        Assert.False(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("correlationId").GetString()));
        Assert.False(response.Headers.Contains("Location"));
    }

    [Fact]
    public async Task Actual_lost_commit_reply_returns_503_and_retry_returns_original_receipt()
    {
        await using var uncertainFactory=root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IInstallationIssuerEvidence>(new VerifiedIssuer());
            services.AddSingleton<IInstallationAcceptanceStore>(new DropCommitOnceStore(db.ApplicationConnectionString));
        }));
        using var uncertainClient=uncertainFactory.CreateClient(); var key=Guid.NewGuid();
        async Task<HttpResponseMessage> Send()
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,"/api/v1/integrations/installations");
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",issuer.IssueToken(new() { Subject="admin",Scope="integrations.install" }));
            request.Headers.Add("X-Tenant-Id",tenant.ToString()); request.Headers.Add("Idempotency-Key",key.ToString());
            request.Content=new StringContent("{\"manifestUrl\":\"https://example.test/a\"}",Encoding.UTF8,"application/json");
            return await uncertainClient.SendAsync(request);
        }
        using var failure=await Send(); Assert.Equal(HttpStatusCode.ServiceUnavailable,failure.StatusCode);
        using var problem=JsonDocument.Parse(await failure.Content.ReadAsStringAsync());
        Assert.Equal("INSTALL_COMMIT_UNKNOWN",problem.RootElement.GetProperty("reasonToken").GetString());
        var originalCorrelation=Guid.ParseExact(problem.RootElement.GetProperty("correlationId").GetString()!,"N");
        Assert.False(failure.Headers.Contains("Location"));
        using var retry=await Send(); Assert.Equal(HttpStatusCode.Accepted,retry.StatusCode);
        using var receipt=JsonDocument.Parse(await retry.Content.ReadAsStringAsync());
        Assert.Equal(originalCorrelation,receipt.RootElement.GetProperty("correlationId").GetGuid());
        Assert.Equal(1L,await Execute("SELECT count(*) FROM platform.installations WHERE tenant_id=$1",tenant));
        Assert.Equal(1L,await Execute("SELECT count(*) FROM platform.installation_work WHERE tenant_id=$1",tenant));
        Assert.Equal(1L,await Execute("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND action='installation.accepted'",tenant));
    }

    [Fact]
    public async Task Oversized_body_and_wrong_content_type_are_closed()
    {
        using var large = await Post("{\"manifestUrl\":\"https://example.test/" + new string('a', 17000) + "\"}");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/integrations/installations");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.IssueToken(new() { Subject="admin", Scope="integrations.install" }));
        request.Headers.Add("X-Tenant-Id", tenant.ToString());
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Content = new StringContent("{}", Encoding.UTF8, "text/plain");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task Missing_real_issuer_evidence_denies_by_default()
    {
        using var defaultClient = root.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/integrations/installations");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.IssueToken(new() { Subject="admin", Scope="integrations.install" }));
        request.Headers.Add("X-Tenant-Id", tenant.ToString());
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Content = new StringContent("{\"manifestUrl\":\"https://example.test/a\"}", Encoding.UTF8, "application/json");
        using var response = await defaultClient.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
