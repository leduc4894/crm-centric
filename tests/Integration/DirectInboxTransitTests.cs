using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Integration.Fixtures;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class DirectInboxTransitTests : DirectInboxTransitFixture
{
    private readonly Guid tenant = Guid.NewGuid(), connection = Guid.NewGuid(), inbox = Guid.NewGuid();
    [Fact]
    public async Task Transit_binding_rejects_substitution()
    {
        var store = new DirectInboxTransit(encryptIdentity, decryptIdentity);
        var payload = Encoding.UTF8.GetBytes("synthetic event data");
        var encrypt = await store.EncryptAsync(tenant, connection, inbox, payload, default);
        Assert.True(encrypt.Success); Assert.NotNull(encrypt.Ciphertext);
        var decrypt = await store.DecryptAsync(tenant, connection, inbox, encrypt.Ciphertext!, default);
        Assert.True(decrypt.Success); Assert.Equal(payload, decrypt.Plaintext);
        foreach (var (t,c,i) in new[] { (Guid.NewGuid(),connection,inbox), (tenant,Guid.NewGuid(),inbox), (tenant,connection,Guid.NewGuid()) })
        {
            var denied = await store.DecryptAsync(t,c,i,encrypt.Ciphertext!,default);
            Assert.False(denied.Success); Assert.NotEqual(Guid.Empty,denied.CorrelationId); Assert.Null(denied.Plaintext);
        }
    }

    [Fact]
    public async Task Transit_denied_or_unavailable_fails_closed()
    {
        var payload = Encoding.UTF8.GetBytes("synthetic event data");
        var reversed = new DirectInboxTransit(decryptIdentity, encryptIdentity);
        var denied = await reversed.EncryptAsync(tenant, connection, inbox, payload, default);
        Assert.False(denied.Success); Assert.NotEqual(Guid.Empty, denied.CorrelationId); Assert.Null(denied.Ciphertext);
        await bao.SealAsync();
        var outage = await new DirectInboxTransit(encryptIdentity, decryptIdentity).EncryptAsync(tenant, connection, inbox, payload, default);
        Assert.False(outage.Success); Assert.NotEqual(Guid.Empty, outage.CorrelationId); Assert.Null(outage.Ciphertext);
    }
    [Fact]
    public async Task Workload_policies_deny_cross_purpose_and_key_administration()
    {
        foreach (var identity in new[] { encryptIdentity, decryptIdentity })
        {
            foreach (var path in new[] { "v1/inbox-transit/keys/inbox/rotate", "v1/inbox-transit/export/encryption-key/inbox" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { }) };
                using var response = await identity.SendAsync(request, default);
                Assert.False(response.IsSuccessStatusCode);
            }
        }
        var reversed = new DirectInboxTransit(decryptIdentity, encryptIdentity);
        var denied = await reversed.EncryptAsync(tenant, connection, inbox, Encoding.UTF8.GetBytes("sample"), default);
        Assert.False(denied.Success);
    }

    [Fact]
    public async Task Payload_boundaries_and_tampering_fail_safely()
    {
        var store = new DirectInboxTransit(encryptIdentity, decryptIdentity);
        var tooLarge = await store.EncryptAsync(tenant, connection, inbox, new byte[256 * 1024 + 1], default);
        Assert.False(tooLarge.Success); Assert.Equal("PAYLOAD_TOO_LARGE", tooLarge.Reason);
        var payload = Encoding.UTF8.GetBytes("synthetic-private-event");
        var cipher = await store.EncryptAsync(tenant, connection, inbox, payload, default);
        Assert.True(cipher.Success);
        var broken = cipher.Ciphertext![..^2] + "!!";
        var result = await store.DecryptAsync(tenant, connection, inbox, broken, default);
        Assert.False(result.Success); Assert.Null(result.Plaintext); Assert.NotEqual(Guid.Empty, result.CorrelationId);
        Assert.DoesNotContain("synthetic-private-event", result.ToString());
        Assert.DoesNotContain(broken, result.ToString());
    }

    [Fact]
    public async Task Maximum_payload_round_trips_and_encrypt_identity_cannot_decrypt()
    {
        var payload = new byte[256 * 1024];
        System.Security.Cryptography.RandomNumberGenerator.Fill(payload);
        var store = new DirectInboxTransit(encryptIdentity, decryptIdentity);
        var cipher = await store.EncryptAsync(tenant, connection, inbox, payload, default);
        Assert.True(cipher.Success);
        var copy = await store.DecryptAsync(tenant, connection, inbox, cipher.Ciphertext!, default);
        Assert.True(copy.Success); Assert.Equal(payload, copy.Plaintext);
        var wrong = new DirectInboxTransit(encryptIdentity, encryptIdentity);
        var denied = await wrong.DecryptAsync(tenant, connection, inbox, cipher.Ciphertext!, default);
        Assert.False(denied.Success); Assert.Null(denied.Plaintext);
    }

}
