using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration.Fixtures;

public class DirectActionTransitFixture : IAsyncLifetime, IAsyncDisposable
{
    internal readonly OpenBaoFixture bao = new();
    private HttpClient admin = null!;
    internal OpenBaoIdentity encryptIdentity = null!;
    internal OpenBaoIdentity decryptIdentity = null!;
    public async Task InitializeAsync()
    {
        await bao.StartAsync(); await bao.InitializeAsync(); await bao.UnsealAsync();
        admin = bao.CreateOperatorClient();
        await Configure("sys/mounts/action-transit", new { type = "transit" });
        await Configure("action-transit/keys/action", new { type = "aes256-gcm96" });
        await Configure("sys/auth/approle", new { type = "approle" });
        encryptIdentity = await CreateIdentity("action-encrypt", "action-transit/encrypt/action");
        decryptIdentity = await CreateIdentity("action-decrypt", "action-transit/decrypt/action");
    }
    internal Task SealForTestAsync() => bao.SealAsync();
    protected Task RotateActionKeyAsync() => Configure("action-transit/keys/action/rotate", new { });
    private async Task Configure(string path, object body)
    {
        using var response = await admin.PostAsJsonAsync("v1/" + path, body); response.EnsureSuccessStatusCode();
    }
    private async Task<OpenBaoIdentity> CreateIdentity(string role, string allowedPath)
    {
        await Configure("sys/policies/acl/" + role, new { policy = $"path \"{allowedPath}\" {{ capabilities = [\"update\"] }}" });
        await Configure("auth/approle/role/" + role, new { token_policies = role, token_ttl = 900, token_max_ttl = 3600, secret_id_num_uses = 1, secret_id_ttl = 300 });
        var roleId = await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/" + role + "/role-id");
        using var wrapRequest = new HttpRequestMessage(HttpMethod.Post, "v1/auth/approle/role/" + role + "/secret-id");
        wrapRequest.Headers.Add("X-Vault-Wrap-TTL", "5m");
        using var wrap = await admin.SendAsync(wrapRequest); wrap.EnsureSuccessStatusCode();
        var data = await wrap.Content.ReadFromJsonAsync<JsonElement>();
        return new OpenBaoIdentity(bao.Address, bao.Authority, role, roleId.GetProperty("data").GetProperty("role_id").GetString()!, data.GetProperty("wrap_info").GetProperty("token").GetString()!);
    }
    public async Task DisposeAsync() { encryptIdentity?.Dispose(); decryptIdentity?.Dispose(); admin?.Dispose(); await bao.DisposeAsync(); }

    async ValueTask IAsyncDisposable.DisposeAsync() => await DisposeAsync();
}
