using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Integration.Fixtures;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Platform.Infrastructure.Secrets;
using Platform.Api.Operations;
using Xunit;

namespace Integration.Compose;

public sealed class OpenBaoOperationsTests : IAsyncLifetime
{
    private readonly OpenBaoFixture server = new(useIsolatedCompose: true);
    public Task InitializeAsync() => server.StartAsync();
    public Task DisposeAsync() => server.DisposeAsync().AsTask();

    [Fact]
    public async Task RestartIsSealedUntilOperatorUnseals()
    {
        await server.AssertDedicatedNetworkAsync();
        await server.InitializeAsync();
        await server.UnsealAsync();
        using var client = server.CreateOperatorClient();
        using var write = await client.PostAsJsonAsync("v1/sys/policies/acl/restart-proof", new { policy = "path \"fixture\" { capabilities = [\"deny\"] }" });
        write.EnsureSuccessStatusCode();
        await server.RestartSealedAsync();
        await server.WaitForContainerHealthAsync("unhealthy");
        using var restartedClient = server.CreateOperatorClient();
        using var sealedRead = await restartedClient.GetAsync("v1/sys/policies/acl/restart-proof");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, sealedRead.StatusCode);
        await server.UnsealAsync();
        await server.WaitForContainerHealthAsync("healthy");
        using var read = await restartedClient.GetAsync("v1/sys/policies/acl/restart-proof");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    }

    [Fact]
    public async Task ApplicationWithoutBootstrapIsNotReady()
    {
        await server.InitializeAsync();
        await server.UnsealAsync();
        using var identity = new OpenBaoIdentity(server.Address, server.Authority, "inbound", "missing-role", null);
        var result = await Read(identity);
        Assert.Equal(SecretStatus.OperatorRequired, result.Status);
        Assert.Equal("OPENBAO_REISSUE_REQUIRED", result.Reason);
        Assert.NotEqual(Guid.Empty, result.CorrelationId);
        await using var api = new ApiFactory(new Dictionary<string, string?> { ["ConnectionStrings:Platform"] = "Host=127.0.0.1;Database=unreachable;Username=fixture" });
        using var client = api.CreateClient();
        var checks = api.Services.GetService<HealthCheckService>();
        Assert.NotNull(checks);
        var report = await checks.CheckHealthAsync(check => check.Name == "openbao-integration");
        var entry = Assert.Single(report.Entries).Value;
        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Equal("OPENBAO_REISSUE_REQUIRED", entry.Description);
        using var live = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
    }

    private static Task<SecretResult> Read(OpenBaoIdentity identity) =>
        new OpenBaoSecretStore(identity, Guid.NewGuid(), Guid.NewGuid(), SecretDirection.Inbound,
            NullLogger<OpenBaoSecretStore>.Instance).ReadAsync(SecretReference.Create(), default);

    [Fact]
    public async Task ExpiredSecretIdRequiresReissue()
    {
        await server.InitializeAsync();
        await server.UnsealAsync();
        using var admin = server.CreateOperatorClient();
        async Task Set(string path, object value)
        {
            using var response = await admin.PostAsJsonAsync("v1/" + path, value);
            response.EnsureSuccessStatusCode();
        }
        await Set("sys/auth/approle", new { type = "approle" });
        await Set("sys/mounts/secret", new { type = "kv", options = new { version = "2" } });
        await Set("sys/policies/acl/inbound", new { policy = "path \"secret/data/inbound/*\" { capabilities = [\"read\"] }" });
        const string role = "auth/approle/role/inbound";
        await Set(role, new { token_policies = "inbound", token_ttl = 900, token_max_ttl = 3600, secret_id_num_uses = 1, secret_id_ttl = 2 });
        var record = await admin.GetFromJsonAsync<JsonElement>("v1/" + role + "/role-id");
        var roleId = record.GetProperty("data").GetProperty("role_id").GetString()!;
        async Task<OpenBaoIdentity> Issue()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "v1/" + role + "/secret-id");
            request.Headers.Add("X-Vault-Wrap-TTL", "5m");
            using var response = await admin.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var wrapped = await response.Content.ReadFromJsonAsync<JsonElement>();
            return new(server.Address, server.Authority, "inbound", roleId, wrapped.GetProperty("wrap_info").GetProperty("token").GetString()!);
        }
        using var old = await Issue();
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.Equal(SecretStatus.OperatorRequired, (await Read(old)).Status);
        await Set(role, new { token_policies = "inbound", token_ttl = 900, token_max_ttl = 3600, secret_id_num_uses = 1, secret_id_ttl = 300 });
        using var fresh = await Issue();
        var tenant = Guid.NewGuid();
        var installation = Guid.NewGuid();
        var probe = SecretReference.Create();
        var store = new OpenBaoSecretStore(fresh, tenant, installation, SecretDirection.Inbound, NullLogger<OpenBaoSecretStore>.Instance);
        await using var factory = new ApiFactory(new Dictionary<string, string?> { ["ConnectionStrings:Platform"] = "Host=127.0.0.1;Database=unreachable;Username=fixture" });
        await using var api = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddScoped(_ => new OpenBaoReadinessBinding(store, probe))));
        using var client = api.CreateClient();
        var checks = api.Services.GetRequiredService<HealthCheckService>();
        async Task<HealthReportEntry> ProbeAsync()
        {
            var report = await checks.CheckHealthAsync(registration => registration.Tags.Contains("integration"));
            var entry = Assert.Single(report.Entries);
            Assert.Equal("openbao-integration", entry.Key);
            Assert.NotEqual(Guid.Empty, Assert.IsType<Guid>(entry.Value.Data["correlationId"]));
            using var live = await client.GetAsync("/health/live");
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
            return entry.Value;
        }
        var missing = await ProbeAsync();
        Assert.Equal(HealthStatus.Unhealthy, missing.Status);
        Assert.Equal("SECRET_NOT_FOUND", missing.Description);
        await Set($"secret/data/inbound/{tenant:D}/{installation:D}/{probe.Id:D}",
            new { data = new { value = Convert.ToBase64String("ready"u8) } });
        Assert.Equal(HealthStatus.Healthy, (await ProbeAsync()).Status);
        await server.SealAsync();
        var sealedResult = await ProbeAsync();
        Assert.Equal(HealthStatus.Unhealthy, sealedResult.Status);
        Assert.Equal("OPENBAO_UNAVAILABLE", sealedResult.Description);
    }

    [Fact]
    public async Task NoSecretInImageOrLogs()
    {
        await server.InitializeAsync();
        await server.UnsealAsync();
        using var admin = server.CreateOperatorClient();
        using var mount = await admin.PostAsJsonAsync("v1/sys/mounts/secret", new { type = "kv", options = new { version = "2" } });
        mount.EnsureSuccessStatusCode();
        var value = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var write = await admin.PostAsJsonAsync("v1/secret/data/probe", new { data = new { value } });
        write.EnsureSuccessStatusCode();
        await server.AssertCleanRuntimeEvidenceAsync(value);
    }
}
