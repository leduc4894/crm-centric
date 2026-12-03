using System.Net.Http.Json;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class DirectInboxDedupOpenBaoTests : IAsyncLifetime
{
    private readonly OpenBaoFixture bao = new();
    private HttpClient admin = null!;
    private OpenBaoIdentity identity = null!;
    private readonly byte[] synthetic = Enumerable.Repeat((byte)27, 32).ToArray();
    public async Task InitializeAsync()
    {
        await bao.StartAsync(); await bao.InitializeAsync(); await bao.UnsealAsync();
        admin = bao.CreateOperatorClient();
        await Configure("sys/mounts/secret", new { type = "kv", options = new { version = "2" } });
        await Configure("secret/data/platform/direct-inbox-dedup/v1", new { data = new { value = Convert.ToBase64String(synthetic) }, options = new { cas = 0 } });
        await Configure("sys/auth/approle", new { type = "approle" });
        const string role = "inbox-dedup-reader";
        await Configure("sys/policies/acl/" + role, new { policy = "path \"secret/data/platform/direct-inbox-dedup/v1\" { capabilities = [\"read\"] }" });
        await Configure("auth/approle/role/" + role, new { token_policies = role, token_ttl = 900, token_max_ttl = 3600, secret_id_num_uses = 1, secret_id_ttl = 300 });
        var roleId = await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/" + role + "/role-id");
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/auth/approle/role/" + role + "/secret-id");
        request.Headers.Add("X-Vault-Wrap-TTL", "5m");
        using var response = await admin.SendAsync(request); response.EnsureSuccessStatusCode();
        var wrapped = await response.Content.ReadFromJsonAsync<JsonElement>();
        identity = new OpenBaoIdentity(bao.Address, bao.Authority, role, roleId.GetProperty("data").GetProperty("role_id").GetString()!, wrapped.GetProperty("wrap_info").GetProperty("token").GetString()!);
    }
    private async Task Configure(string path, object body)
    { using var response = await admin.PostAsJsonAsync("v1/" + path, body); response.EnsureSuccessStatusCode(); }
    public async Task DisposeAsync() { identity?.Dispose(); admin?.Dispose(); await bao.DisposeAsync(); }

    [Fact]
    public async Task Dedicated_reader_returns_provisioned_key_and_fails_closed_on_outage()
    {
        var reader = new DirectInboxDedupOpenBao(identity);
        Assert.Equal(synthetic, await reader.ReadAsync(default));
        using var write = new HttpRequestMessage(HttpMethod.Post, "v1/secret/data/platform/direct-inbox-dedup/v1") { Content = JsonContent.Create(new { data = new { value = "AA==" } }) };
        using var denied = await identity.SendAsync(write, default);
        Assert.False(denied.IsSuccessStatusCode);
        await bao.SealAsync();
        Assert.Null(await reader.ReadAsync(default));
    }
    [Fact]
    public async Task Database_guard_uses_provisioned_bao_key_and_fails_closed_when_bao_is_sealed()
    {
        var db = new PostgresFixture(durableCommits: true);
        await db.InitializeAsync();
        try
        {
            await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
            {
                await owner.OpenAsync();
                await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
                    .UseNpgsql(owner, p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
                await context.Database.MigrateAsync();
                await DatabaseRoleGrants.ApplyAsync(owner, db.ApplicationRole, default);
                await using var insert = new NpgsqlCommand("INSERT INTO integration.direct_inbox_dedup_authority(singleton,key_version,fingerprint) VALUES (true,1,$1)", owner);
                insert.Parameters.AddWithValue(DirectInboxDedupKey.Fingerprint(synthetic));
                await insert.ExecuteNonQueryAsync();
            }
            await using var source = NpgsqlDataSource.Create(db.ApplicationConnectionString);
            var reader = new DirectInboxDedupOpenBao(identity);
            var guard = new DirectInboxDedupGuard(source, reader.ReadAsync);
            var tenant = Guid.NewGuid(); var connection = Guid.NewGuid();
            var first = await guard.ComputeAsync(tenant, connection, "urn:synthetic", "id-1", default);
            Assert.True(first.Success); Assert.NotNull(first.Digest);
            var restarted = new DirectInboxDedupGuard(source, reader.ReadAsync);
            var retry = await restarted.ComputeAsync(tenant, connection, "urn:synthetic", "id-1", default);
            Assert.True(retry.Success); Assert.Equal(first.Digest, retry.Digest);
            await bao.SealAsync();
            var outage = await guard.ComputeAsync(tenant, connection, "urn:synthetic", "id-1", default);
            Assert.False(outage.Success); Assert.Null(outage.Digest); Assert.NotEqual(Guid.Empty, outage.CorrelationId);
        }
        finally { await db.DisposeAsync(); }
    }
}
