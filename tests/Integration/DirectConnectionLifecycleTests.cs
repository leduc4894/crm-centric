using System.Net;
using System.Text.Json;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectConnectionLifecycleTests() : DefinitionEndpointFixture(durableCommits: true, enableDirectConnectionLifecycle: true)
{
    private const string Scope = "integrations.install";
    private const string BasePath = "/api/v1/integrations/connections";

    [Fact]
    public async Task Activation_and_disable_require_admin_version_and_configured_capability()
    {
        using var created = await Send(HttpMethod.Post, BasePath,
            "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: Scope);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        var path = $"{BasePath}/{id:D}";
        using var missing = await Send(HttpMethod.Post, path + "/activate", scope: Scope);
        await Problem(missing, HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED");
        using var incomplete = await Send(HttpMethod.Post, path + "/activate", match: ["\"v1\""], scope: Scope);
        await Problem(incomplete, HttpStatusCode.Conflict, "DIRECT_CONNECTION_INCOMPLETE");
        using var denied = await Send(HttpMethod.Post, path + "/activate", subject: "agent", match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var foreign = await Send(HttpMethod.Post, path + "/activate", subject: "other", selected: other.ToString(), match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        await SeedInboundCapability(id);
        using var active = await Send(HttpMethod.Post, path + "/activate", match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.OK, active.StatusCode);
        Assert.Equal("\"v2\"", active.Headers.ETag?.ToString());
        using (var activeJson = JsonDocument.Parse(await active.Content.ReadAsStringAsync())) Assert.Equal("active", activeJson.RootElement.GetProperty("state").GetString());
        using var blockedChange = await Send(HttpMethod.Put, path + "/event-catalog/2", "{\"source\":\"lms\",\"type\":\"changed\",\"schemaVersion\":2,\"emailPointer\":\"/email\",\"dataSchema\":{\"type\":\"object\"}}", match: ["\"v2\""], scope: Scope);
        Assert.Equal(HttpStatusCode.Conflict, blockedChange.StatusCode);
        using var stale = await Send(HttpMethod.Post, path + "/disable", match: ["\"v1\""], scope: Scope);
        await Problem(stale, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
        using var disabled = await Send(HttpMethod.Post, path + "/disable", match: ["\"v2\""], scope: Scope);
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        Assert.Equal("\"v3\"", disabled.Headers.ETag?.ToString());
        using var disabledJson = JsonDocument.Parse(await disabled.Content.ReadAsStringAsync());
        Assert.Equal("disabled", disabledJson.RootElement.GetProperty("state").GetString());
        Assert.Equal(0, await Count("crm.contacts", tenant));
    }

    [Fact]
    public async Task Disable_waits_for_probe_and_prevents_new_probe()
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: Scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        await SeedInboundCapability(id);
        using var active = await Send(HttpMethod.Post, $"{BasePath}/{id:D}/activate", match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.OK, active.StatusCode);
        var lease = await DirectProbeLease.AcquireAsync(db.ApplicationConnectionString, tenant, id, default);
        Task<HttpResponseMessage> pending;
        try
        {
            pending = Send(HttpMethod.Post, $"{BasePath}/{id:D}/disable", match: ["\"v2\""], scope: Scope);
            await Task.Delay(500);
            Assert.False(pending.IsCompleted);
        }
        finally { await lease.DisposeAsync(); }
        using var disabled = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString);
        await app.OpenAsync();
        await using var tx = await app.BeginTransactionAsync();
        await using (var setting = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", app, tx))
        { setting.Parameters.AddWithValue(tenant.ToString()); await setting.ExecuteNonQueryAsync(); }
        await using var admit = new NpgsqlCommand("SELECT platform.admit_direct_credential_test($1,$2,$3,$4)", app, tx);
        foreach (object value in new object[] { tenant, id, Issuer, "owner" }) admit.Parameters.Add(new NpgsqlParameter { Value = value });
        Assert.Equal(false, await admit.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Active_connection_still_allows_admin_to_revoke_credential()
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: Scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        await SeedInboundCapability(id);
        using var active = await Send(HttpMethod.Post, $"{BasePath}/{id:D}/activate", match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.OK, active.StatusCode);
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString);
        await app.OpenAsync();
        await using var tx = await app.BeginTransactionAsync();
        await using (var setting = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", app, tx))
        { setting.Parameters.AddWithValue(tenant.ToString()); await setting.ExecuteNonQueryAsync(); }
        await using var revoke = new NpgsqlCommand("SELECT status FROM platform.revoke_direct_credential($1,$2,$3,$4,$5,$6,$7,$8)", app, tx);
        foreach (object value in new object[] { tenant, id, "inbound-hmac", Guid.NewGuid(), 2L, Issuer, "owner", Guid.NewGuid().ToString() }) revoke.Parameters.Add(new NpgsqlParameter { Value = value });
        Assert.Equal("revoked", await revoke.ExecuteScalarAsync());
        await tx.CommitAsync();
    }

    [Fact]
    public async Task Pending_credential_operation_prevents_activation()
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: Scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        await SeedInboundCapability(id);
        await using (var app = new NpgsqlConnection(db.ApplicationConnectionString))
        {
            await app.OpenAsync(); await using var tx = await app.BeginTransactionAsync();
            await using (var setting = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", app, tx))
            { setting.Parameters.AddWithValue(tenant.ToString()); await setting.ExecuteNonQueryAsync(); }
            await using var reserve = new NpgsqlCommand("SELECT status FROM platform.reserve_direct_credential($1,$2,$3,$4,$5,$6,$7,$8,$9)", app, tx);
            foreach (object value in new object[] { tenant, id, "outbound-api-key", Guid.NewGuid(), new byte[32], 1L, Issuer, "owner", Guid.NewGuid().ToString() }) reserve.Parameters.Add(new NpgsqlParameter { Value = value });
            Assert.Equal("reserved", await reserve.ExecuteScalarAsync());
            await tx.CommitAsync();
        }
        using var activation = await Send(HttpMethod.Post, $"{BasePath}/{id:D}/activate", match: ["\"v1\""], scope: Scope);
        await Problem(activation, HttpStatusCode.Conflict, "DIRECT_CONNECTION_INCOMPLETE");
    }

    [Fact]
    public async Task Audit_failure_rolls_back_activation_and_version()
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: Scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        await SeedInboundCapability(id);
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();
            await using var reject = new NpgsqlCommand("ALTER TABLE audit.entries ADD CHECK(action <> 'connection.activated')", owner);
            await reject.ExecuteNonQueryAsync();
        }
        var path = $"{BasePath}/{id:D}";
        using var failed = await Send(HttpMethod.Post, path + "/activate", match: ["\"v1\""], scope: Scope);
        await Problem(failed, HttpStatusCode.ServiceUnavailable, "DIRECT_CONNECTION_UNAVAILABLE");
        using var read = await Send(HttpMethod.Get, path, scope: Scope);
        Assert.Equal("\"v1\"", read.Headers.ETag?.ToString());
        using var state = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal("draft", state.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Downgrade_refuses_to_erase_activated_connection_history()
    {
        // Exercise the lifecycle downgrade itself before later subscription
        // revisions introduce their own independent rollback fence.
        await using (var setup = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await setup.OpenAsync();
            await using var before = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(setup,
                p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
            await before.GetService<IMigrator>().MigrateAsync("20261201066000_DirectActionCatalog");
        }
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: Scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        await SeedInboundCapability(id);
        using var active = await Send(HttpMethod.Post, $"{BasePath}/{id:D}/activate", match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.OK, active.StatusCode);
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options;
        await using var context = new PlatformDbContext(options);
        var error = await Assert.ThrowsAsync<PostgresException>(() => context.GetService<IMigrator>().MigrateAsync("20261201064000_DirectEventCatalogAccess"));
        Assert.Equal("DIRECT_CONNECTION_LIFECYCLE_ROLLBACK_UNSAFE", error.MessageText);
        await using (var verify = new NpgsqlCommand("SELECT to_regclass('integration.direct_action_catalog') IS NOT NULL", owner))
            Assert.Equal(true, await verify.ExecuteScalarAsync());
        using var read = await Send(HttpMethod.Get, $"{BasePath}/{id:D}", scope: Scope);
        using var state = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal("active", state.RootElement.GetProperty("state").GetString());
    }

    private async Task SeedInboundCapability(Guid id)
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        await using var tx = await owner.BeginTransactionAsync();
        await using (var tenantSetting = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", owner, tx))
        { tenantSetting.Parameters.AddWithValue(tenant.ToString()); await tenantSetting.ExecuteNonQueryAsync(); }
        var operation = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand("INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,id,idempotency_key,actor_issuer,actor_subject,slot,fingerprint,expected_version,state) VALUES($1,$2,$3,$4,$5,'owner','inbound-hmac',$6,1,'published')", owner, tx))
        {
            seed.Parameters.AddWithValue(tenant); seed.Parameters.AddWithValue(id); seed.Parameters.AddWithValue(operation);
            seed.Parameters.AddWithValue(Guid.NewGuid()); seed.Parameters.AddWithValue(Issuer); seed.Parameters.AddWithValue(new byte[32]);
            await seed.ExecuteNonQueryAsync();
        }
        await using (var binding = new NpgsqlCommand("INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status) VALUES($1,$2,'inbound-hmac',1,$3,'fixture_key','active')", owner, tx))
        {
            binding.Parameters.AddWithValue(tenant); binding.Parameters.AddWithValue(id); binding.Parameters.AddWithValue(operation);
            await binding.ExecuteNonQueryAsync();
        }
        await using (var catalog = new NpgsqlCommand("INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema) VALUES($1,$2,1,'lms','registered','/email','{\"type\":\"object\"}'::jsonb)", owner, tx))
        {
            catalog.Parameters.AddWithValue(tenant); catalog.Parameters.AddWithValue(id);
            await catalog.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }
}
