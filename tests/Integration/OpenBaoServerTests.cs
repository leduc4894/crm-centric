using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Integration.Fixtures;
using Xunit;

namespace Integration;

public sealed class OpenBaoServerTests
{
    [Fact]
    public async Task SealedServerRejectsSecretReadUntilUnsealed()
    {
        await using var server = new OpenBaoFixture();
        await server.StartAsync();
        await server.AssertDedicatedNetworkAsync();
        using var untrusted = new HttpClient { BaseAddress = server.Address };
        await Assert.ThrowsAsync<HttpRequestException>(() => untrusted.GetAsync("v1/sys/health"));
        await server.InitializeAsync();
        using var client = server.CreateOperatorClient();
        using var sealedRead = await client.GetAsync("v1/secret/data/probe");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, sealedRead.StatusCode);
        await server.UnsealAsync();
        using var mount = await client.PostAsJsonAsync("v1/sys/mounts/secret", new { type = "kv", options = new { version = "2" } });
        mount.EnsureSuccessStatusCode();
        var value = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var write = await client.PostAsJsonAsync("v1/secret/data/probe", new { data = new { value } });
        write.EnsureSuccessStatusCode();
        var read = await client.GetFromJsonAsync<JsonElement>("v1/secret/data/probe");
        Assert.True(value == read.GetProperty("data").GetProperty("data").GetProperty("value").GetString());
        var snapshot = await server.SnapshotAsync();
        Assert.NotEmpty(snapshot);
        CryptographicOperations.ZeroMemory(snapshot);
        await server.SealAsync();
        using var sealedAgain = await client.GetAsync("v1/secret/data/probe");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, sealedAgain.StatusCode);
    }
}
