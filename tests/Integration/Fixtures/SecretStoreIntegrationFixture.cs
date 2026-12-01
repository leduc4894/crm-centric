using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration.Fixtures;

public abstract class SecretStoreIntegrationFixture : IAsyncLifetime
{
    protected readonly PostgresFixture postgres = new(durableCommits: true);
    protected readonly OpenBaoFixture bao = new();
    protected readonly Guid tenant = Guid.NewGuid(), installation = Guid.NewGuid(), operation = Guid.NewGuid();
    protected readonly byte[] key = RandomNumberGenerator.GetBytes(32), value = RandomNumberGenerator.GetBytes(32);
    protected NpgsqlDataSource database = null!;
    private NpgsqlConnection owner = null!;
    private OpenBaoIdentity identity = null!;
    private HttpClient admin = null!;

    public async Task InitializeAsync()
    {
        await postgres.InitializeAsync();
        database = NpgsqlDataSource.Create(postgres.ApplicationConnectionString);
        owner = new(postgres.MigrationConnectionString);
        await owner.OpenAsync();
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseNpgsql(owner, p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        await context.Database.MigrateAsync();
        await DatabaseRoleGrants.ApplyAsync(owner, postgres.ApplicationRole, default);
        await Sql("INSERT INTO platform.staff_bindings VALUES('issuer','subject','active','fixture')");
        await Sql("SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','test')", tenant);
        await Sql("SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        await Sql("INSERT INTO integration.installations(tenant_id,id) VALUES($1,$2)", tenant, installation);
        await bao.StartAsync();
        await bao.InitializeAsync();
        await bao.UnsealAsync();
        admin = bao.CreateOperatorClient();
        await Configure("sys/mounts/secret", new { type = "kv", options = new { version = "2" } });
        await Configure("sys/auth/approle", new { type = "approle" });
        await Configure("sys/policies/acl/inbound", new { policy = "path \"secret/data/inbound/*\" { capabilities = [\"read\",\"create\",\"update\"] }" });
        await Configure("auth/approle/role/inbound", new { token_policies = "inbound", token_ttl = 900, token_max_ttl = 3600, secret_id_num_uses = 1, secret_id_ttl = 300 });
        var role = await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/inbound/role-id");
        using var wrap = new HttpRequestMessage(HttpMethod.Post, "v1/auth/approle/role/inbound/secret-id");
        wrap.Headers.Add("X-Vault-Wrap-TTL", "5m");
        using var response = await admin.SendAsync(wrap);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        identity = new(bao.Address, bao.Authority, "inbound", role.GetProperty("data").GetProperty("role_id").GetString()!,
            json.GetProperty("wrap_info").GetProperty("token").GetString()!);
    }

    protected Task AttachTrustAsync() => TrustedInstallationFixture.AttachAsync(owner, tenant, installation, operation.ToString());

    protected Task<(string RoleId,string Wrapper)> ReadOnlyChallengeCredentialsAsync(SecretReference reference) =>
        ExactPathCredentialsAsync(reference, "challenge-reader", false);

    protected async Task<(string RoleId,string Wrapper)> ExactPathCredentialsAsync(SecretReference reference, string roleName, bool writer)
    {
        var capabilities = writer ? "\"read\",\"create\"" : "\"read\"";
        await Configure("sys/policies/acl/"+roleName,new { policy =
            $"path \"secret/data/inbound/{tenant:D}/{installation:D}/{reference.Id:D}\" {{ capabilities = [{capabilities}] }}" });
        await Configure("auth/approle/role/"+roleName,new { token_policies=roleName,token_ttl=900,token_max_ttl=3600,secret_id_num_uses=1,secret_id_ttl=300 });
        var role=await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/"+roleName+"/role-id");
        using var wrap=new HttpRequestMessage(HttpMethod.Post,"v1/auth/approle/role/"+roleName+"/secret-id");
        wrap.Headers.Add("X-Vault-Wrap-TTL","5m");
        using var response=await admin.SendAsync(wrap);
        response.EnsureSuccessStatusCode();
        var wrapped=await response.Content.ReadFromJsonAsync<JsonElement>();
        return (role.GetProperty("data").GetProperty("role_id").GetString()!,
            wrapped.GetProperty("wrap_info").GetProperty("token").GetString()!);
    }

    protected Task AllowOutboundStorageAsync(Guid tenantId, Guid installationId) =>
        Configure("sys/policies/acl/inbound", new { policy =
            $"path \"secret/data/outbound/{tenantId:D}/{installationId:D}/*\" {{ capabilities = [\"read\",\"create\",\"update\"] }}" });

    private async Task Configure(string path, object body)
    {
        using var response = await admin.PostAsJsonAsync("v1/" + path, body);
        response.EnsureSuccessStatusCode();
    }

    protected async Task<object?> Sql(string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, owner);
        foreach (var v in values) command.Parameters.Add(new NpgsqlParameter { Value = v });
        return await command.ExecuteScalarAsync();
    }

    protected OpenBaoSecretStore Store(Guid t, Guid i, SecretDirection d) =>
        new(identity, t, i, d, NullLogger<OpenBaoSecretStore>.Instance);

    protected SecretProvisioner Service(Func<Guid, Guid, SecretDirection, IOperationSecretStore>? resolve = null) =>
        new(database, resolve ?? Store, key);

    protected Task<ProvisionResult> Provision(SecretProvisioner service, byte[]? payload = null) =>
        service.ProvisionAsync("issuer", "subject", tenant, installation, SecretDirection.Inbound, operation, payload ?? value, default);

    protected Task<ProvisionResult> Recover(SecretProvisioner service) =>
        new SecretReconciler(service).ReconcileAsync("issuer", "subject", tenant, installation, SecretDirection.Inbound, operation, default);

    public async Task DisposeAsync()
    {
        identity?.Dispose();
        admin?.Dispose();
        await bao.DisposeAsync();
        await owner.DisposeAsync();
        await database.DisposeAsync();
        await postgres.DisposeAsync();
    }
}
