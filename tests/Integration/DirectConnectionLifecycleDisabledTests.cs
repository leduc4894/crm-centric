using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class DirectConnectionLifecycleDisabledTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task Lifecycle_is_disabled_by_default_until_client_migration()
    {
        const string path = "/api/v1/integrations/connections";
        const string scope = "integrations.install";
        using var created = await Send(HttpMethod.Post, path, "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: scope);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var response = await Send(HttpMethod.Post, created.Headers.Location + "/activate", match: ["\"v1\""], scope: scope);
        await Problem(response, HttpStatusCode.ServiceUnavailable, "DIRECT_LIFECYCLE_DISABLED");
        using var read = await Send(HttpMethod.Get, created.Headers.Location!.ToString(), scope: scope);
        Assert.Equal("\"v1\"", read.Headers.ETag?.ToString());
    }
    [Fact]
    public async Task Disabled_switch_still_allows_an_existing_active_connection_to_be_disabled()
    {
        const string path = "/api/v1/integrations/connections";
        const string scope = "integrations.install";
        using var created = await Send(HttpMethod.Post, path, "{\"name\":\"LMS\",\"baseUrl\":\"https://lms.example.test\"}", scope: scope);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("id").GetGuid();
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync(); await using var tx = await owner.BeginTransactionAsync();
            await using (var setting = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)", owner, tx))
            { setting.Parameters.AddWithValue(tenant.ToString()); await setting.ExecuteNonQueryAsync(); }
            await using var update = new NpgsqlCommand("UPDATE integration.direct_connections SET state='active',version=2 WHERE tenant_id=$1 AND id=$2", owner, tx);
            update.Parameters.AddWithValue(tenant); update.Parameters.AddWithValue(id); await update.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }
        using var disabled = await Send(HttpMethod.Post, $"{path}/{id:D}/disable", match: ["\"v2\""], scope: scope);
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        Assert.Equal("\"v3\"", disabled.Headers.ETag?.ToString());
    }

}
