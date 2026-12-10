using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Integration.Fixtures;
using Npgsql;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class OpenBaoRecoveryTests : SecretStoreIntegrationFixture
{
    private async Task<SecretReference> ActiveReference()
    {
        Assert.Equal("active", (await Provision(Service())).State);
        return SecretReference.Restore(Assert.IsType<Guid>(
            await Sql("SELECT reference_id FROM integration.credential_bindings WHERE operation_id=$1", operation)));
    }

    [Fact]
    public async Task SnapshotRestoreRequiresUnsealAndRetainsReferences()
    {
        var reference = await ActiveReference();
        var snapshot = await bao.SnapshotAsync();
        try
        {
            await using var target = await bao.RestoreToIsolatedTargetAsync(snapshot);
            using var client = target.CreateOperatorClient();
            var path = $"v1/secret/data/inbound/{tenant:D}/{installation:D}/{reference.Id:D}";
            using var denied = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, denied.StatusCode);
            await target.UnsealAsync();
            var document = await client.GetFromJsonAsync<JsonElement>(path);
            var data = document.GetProperty("data").GetProperty("data");
            Assert.Equal(operation, data.GetProperty("operation_id").GetGuid());
            Assert.True(CryptographicOperations.FixedTimeEquals(value, data.GetProperty("value").GetBytesFromBase64()));
        }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
    }

    [Fact]
    public async Task RestoreBeforeRevocationQuarantinesCredential()
    {
        var reference = await ActiveReference();
        async Task Pg(params string[] args)
        {
            var result = await ContainerImages.Docker(false, ["exec", "-u", "postgres", postgres.Container.Id, .. args]);
            Assert.Equal(0, result.ExitCode);
        }

        await Pg("sh", "-c", "umask 077 && exec pg_dump -Fc -f /dev/shm/recovery.dump \"$1\"", "pg_dump", postgres.DatabaseName);
        var snapshot = await bao.SnapshotAsync();
        OpenBaoFixture target;
        try { target = await bao.RestoreToIsolatedTargetAsync(snapshot); }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
        await using var restoredBao = target;
        await restoredBao.UnsealAsync();
        var lifecycle = new SecretLifecycle(database, Store, Service());
        var revoked = await lifecycle.RevokeAsync("issuer", "subject", tenant, installation, reference, default);
        Assert.Equal("revoked", revoked.State);
        Assert.Equal(reference.Id, await Sql("SELECT target_id FROM audit.entries WHERE action='secret.binding.revoked' AND correlation_id=$1", revoked.CorrelationId.ToString()));
        await Pg("createdb", "recovery");
        await Pg("pg_restore", "--exit-on-error", "-d", "recovery", "/dev/shm/recovery.dump");
        var connectionString = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString) { Database = "recovery" };
        await using var restored = new NpgsqlConnection(connectionString.ConnectionString);
        await restored.OpenAsync();
        async Task<object?> Query(string sql, params object[] parameters)
        {
            await using var cmd = new NpgsqlCommand(sql, restored);
            foreach (var parameter in parameters) cmd.Parameters.Add(new NpgsqlParameter { Value = parameter });
            return await cmd.ExecuteScalarAsync();
        }
        Assert.Equal("active", await Query("SELECT status FROM integration.credential_bindings"));
        using var operatorClient = restoredBao.CreateOperatorClient();
        var data = await operatorClient.GetFromJsonAsync<JsonElement>(
            $"v1/secret/data/inbound/{tenant:D}/{installation:D}/{reference.Id:D}");
        Assert.Equal(operation, data.GetProperty("data").GetProperty("data").GetProperty("operation_id").GetGuid());
        var quarantine = await File.ReadAllTextAsync(Path.Combine(ContainerImages.Root, "infra/openbao/quarantine-restored-bindings.sql"));
        await Query(quarantine);
        await Query(quarantine);
        Assert.Equal("quarantined", await Query("SELECT status FROM integration.credential_bindings"));
        Assert.Equal(1L, await Query("SELECT count(*) FROM audit.entries WHERE action='secret.binding.quarantined'"));
        connectionString = new(postgres.ApplicationConnectionString) { Database = "recovery" };
        await using var app = NpgsqlDataSource.Create(connectionString.ConnectionString);
        var reader = new SecretLifecycle(app, (_, _, _) => throw new InvalidOperationException("Quarantined read reached the store"), Service());
        Assert.Equal("CREDENTIAL_INELIGIBLE", (await reader.ReadAsync("issuer", "subject", tenant, installation, reference, default)).Reason);
        await using var transaction = await restored.BeginTransactionAsync();
        await Query("SELECT set_config('crm.tenant_id',$1,true)", tenant.ToString());
        Assert.Equal(true, await Query("SELECT platform.recover_secret($1,$2,$3,true,$4)",
            tenant, installation, reference.Id, revoked.CorrelationId));
        await transaction.CommitAsync();
        Assert.Equal("revoked", await Query("SELECT status FROM integration.credential_bindings"));
    }

    [Fact]
    public async Task RestoredAppRoleCannotReadOrLoginAfterRecoveryFence()
    {
        var reference = await ActiveReference();
        var path = $"v1/secret/data/inbound/{tenant:D}/{installation:D}/{reference.Id:D}";
        using var admin = bao.CreateOperatorClient();
        var role = await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/inbound/role-id");
        var roleId = role.GetProperty("data").GetProperty("role_id").GetString();
        async Task<string> Issue(HttpClient issuer)
        {
            using var issued = await issuer.PostAsJsonAsync("v1/auth/approle/role/inbound/secret-id", new { });
            issued.EnsureSuccessStatusCode();
            var json = await issued.Content.ReadFromJsonAsync<JsonElement>();
            return json.GetProperty("data").GetProperty("secret_id").GetString()!;
        }
        Task<HttpResponseMessage> Login(HttpClient client, string id) =>
            client.PostAsJsonAsync("v1/auth/approle/login", new { role_id = roleId, secret_id = id });
        using var source = bao.CreateClient();
        using var login = await Login(source, await Issue(admin));
        login.EnsureSuccessStatusCode();
        var authenticated = await login.Content.ReadFromJsonAsync<JsonElement>();
        var token = authenticated.GetProperty("auth").GetProperty("client_token").GetString()!;
        source.DefaultRequestHeaders.Add("X-Vault-Token", token);
        using var first = await source.GetAsync(path);
        first.EnsureSuccessStatusCode();
        var unused = await Issue(admin);
        var snapshot = await bao.SnapshotAsync();
        try
        {
            using var revoked = await source.PostAsync("v1/auth/token/revoke-self", null);
            revoked.EnsureSuccessStatusCode();
            using var destroyed = await admin.PostAsJsonAsync("v1/auth/approle/role/inbound/secret-id/destroy", new { secret_id = unused });
            destroyed.EnsureSuccessStatusCode();
            using var sourceRead = await source.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, sourceRead.StatusCode);
            using var unauthenticatedSource = bao.CreateClient();
            using var sourceLogin = await Login(unauthenticatedSource, unused);
            Assert.Equal(HttpStatusCode.BadRequest, sourceLogin.StatusCode);

            await using var target = await bao.RestoreToIsolatedTargetAsync(snapshot);
            await target.UnsealAsync();
            using var direct = target.CreateClient();
            direct.DefaultRequestHeaders.Add("X-Vault-Token", token);
            using var stale = await direct.GetAsync(path);
            stale.EnsureSuccessStatusCode();
            using var operatorClient = target.CreateClient();
            // Model a separately held, post-restore operator session independent of the restored token tree.
            using var bootstrap = target.CreateOperatorClient();
            var oldSelf = await bootstrap.GetFromJsonAsync<JsonElement>("v1/auth/token/lookup-self");
            var oldAccessor = oldSelf.GetProperty("data").GetProperty("accessor").GetString();
            using var newSession = await bootstrap.PostAsJsonAsync("v1/auth/token/create-orphan",
                new { policies = new[] { "root" }, ttl = "5m" });
            newSession.EnsureSuccessStatusCode();
            var newSessionData = await newSession.Content.ReadFromJsonAsync<JsonElement>();
            operatorClient.DefaultRequestHeaders.Add("X-Vault-Token",
                newSessionData.GetProperty("auth").GetProperty("client_token").GetString()!);
            using var list = new HttpRequestMessage(new HttpMethod("LIST"), "v1/auth/token/accessors");
            using var listed = await operatorClient.SendAsync(list);
            listed.EnsureSuccessStatusCode();
            var inventory = await listed.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(inventory.GetProperty("data").GetProperty("keys").EnumerateArray()
                .Any(entry => entry.GetString() == oldAccessor));
            using var retired = await operatorClient.PostAsJsonAsync("v1/auth/token/revoke-accessor", new { accessor = oldAccessor });
            retired.EnsureSuccessStatusCode();
            using var oldOperatorRead = await bootstrap.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, oldOperatorRead.StatusCode);
            using var disabled = await operatorClient.DeleteAsync("v1/sys/auth/approle");
            disabled.EnsureSuccessStatusCode();
            using var enabled = await operatorClient.PostAsJsonAsync("v1/sys/auth/approle", new { type = "approle" });
            enabled.EnsureSuccessStatusCode();
            using var rebuilt = await operatorClient.PostAsJsonAsync("v1/auth/approle/role/inbound", new
            {
                token_policies = "inbound", token_type = "service", token_ttl = 900, token_max_ttl = 3600,
                secret_id_num_uses = 1, secret_id_ttl = 300
            });
            rebuilt.EnsureSuccessStatusCode();
            using var denied = await direct.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var anonymous = target.CreateClient();
            using var deniedLogin = await Login(anonymous, unused);
            Assert.Equal(HttpStatusCode.BadRequest, deniedLogin.StatusCode);
            var newRole = await operatorClient.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/inbound/role-id");
            roleId = newRole.GetProperty("data").GetProperty("role_id").GetString();
            using var staleSecretId = await Login(anonymous, unused);
            Assert.Equal(HttpStatusCode.BadRequest, staleSecretId.StatusCode);
            using var freshLogin = await Login(anonymous, await Issue(operatorClient));
            freshLogin.EnsureSuccessStatusCode();
            var fresh = await freshLogin.Content.ReadFromJsonAsync<JsonElement>();
            anonymous.DefaultRequestHeaders.Add("X-Vault-Token", fresh.GetProperty("auth").GetProperty("client_token").GetString()!);
            using var freshRead = await anonymous.GetAsync(path);
            freshRead.EnsureSuccessStatusCode();
            using var endSession = await operatorClient.PostAsync("v1/auth/token/revoke-self", null);
            endSession.EnsureSuccessStatusCode();
        }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
    }

    [Fact]
    public async Task LostUnlockMaterialFailsClosed()
    {
        var reference = await ActiveReference();
        var snapshot = await bao.SnapshotAsync();
        try
        {
            await using var target = await bao.RestoreToIsolatedTargetAsync(snapshot, retainQuorum: false);
            await target.UnsealAsync();
            using var client = target.CreateOperatorClient();
            using var read = await client.GetAsync($"v1/secret/data/inbound/{tenant:D}/{installation:D}/{reference.Id:D}");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, read.StatusCode);
        }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
    }

    [Fact]
    public async Task SecretStoreUnavailableDoesNotExposeSecrets()
    {
        var reference = await ActiveReference();
        await bao.SealAsync();
        var result = await Store(tenant, installation, SecretDirection.Inbound).ReadAsync(reference, default);
        Assert.Equal(SecretStatus.Unavailable, result.Status);
        Assert.True(result.Value.IsEmpty);
        Assert.NotEqual(Guid.Empty, result.CorrelationId);
        await bao.AssertCleanRuntimeEvidenceAsync(Convert.ToBase64String(value));
    }
}
