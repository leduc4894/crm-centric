using System.Net;
using System.Text.Json;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectConnectionLifecycleHistoricalMigrationTests() : DefinitionEndpointFixture(durableCommits: true, enableDirectConnectionLifecycle: true, initialMigration: "20261201066000_DirectActionCatalog")
{
    private const string Scope = "integrations.install";
    private const string BasePath = "/api/v1/integrations/connections";

    [Fact]
    public async Task Downgrade_refuses_to_erase_activated_connection_history()
    {
        using var created = await Send(HttpMethod.Post, BasePath, "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: Scope);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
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
