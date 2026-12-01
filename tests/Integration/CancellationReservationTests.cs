using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Integration.Fixtures;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class CancellationReservationTests
{
    [Fact]
    public async Task Vault_metadata_erasure_removes_the_retired_generation_fence()
    {
        await using var vault=new VaultFixture();
        await vault.StartAsync();
        using var store=new VaultKv2SecretStore(vault.Endpoint,"fixture",vault.Token,allowInsecureLoopback:true);
        using var admin=new HttpClient { BaseAddress=vault.Endpoint };
        admin.DefaultRequestHeaders.Add("X-Vault-Token",vault.Token);
        var binding=new VaultSecretBinding(Guid.NewGuid(),Guid.NewGuid(),"challenge",new string('a',64));
        var key=RandomNumberGenerator.GetBytes(32);
        try
        {
            Assert.Equal(VaultCreateResult.Created,await store.CreateAsync(binding,key,default));
            await store.RetireExactAsync(binding,1,default);
            Assert.Equal(VaultCreateResult.Rejected,await store.CreateAsync(binding,key,default));
            using var deleted=await admin.DeleteAsync($"v1/fixture/metadata/{binding.OperationId:N}/{binding.GenerationId:N}/{binding.Purpose}");
            Assert.Equal(HttpStatusCode.NoContent,deleted.StatusCode);
            var unknown=await Assert.ThrowsAsync<VaultSecretException>(()=>store.ObserveRetirementAsync(binding,1,default));
            Assert.Equal("VAULT_RETIRE_UNKNOWN",unknown.Message);
            Assert.Equal(VaultCreateResult.Created,await store.CreateAsync(binding,key,default));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    [Fact]
    public async Task Keycloak_deleting_the_reserved_client_allows_a_late_create()
    {
        await using var issuer=new KeycloakGateFixture();
        await issuer.StartAsync("https://receiver.example",default);
        using var http=new HttpClient { BaseAddress=issuer.Endpoint };
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",issuer.AdminToken);
        var operation=Guid.NewGuid();
        var name=KeycloakClientProvision.ClientIdFor(Guid.NewGuid(),Guid.NewGuid(),"https://receiver.example");
        const string collection="admin/realms/fixture/clients";
        async Task<HttpStatusCode> Create(bool reservation)
        {
            using var response=await http.PostAsJsonAsync(collection,new { id=operation,clientId=name,protocol="openid-connect",
                enabled=false,serviceAccountsEnabled=!reservation,standardFlowEnabled=false,directAccessGrantsEnabled=false });
            return response.StatusCode;
        }
        Assert.Equal(HttpStatusCode.Created,await Create(true));
        Assert.Equal(HttpStatusCode.Conflict,await Create(false));
        using var deleted=await http.DeleteAsync($"{collection}/{operation:D}");
        Assert.Equal(HttpStatusCode.NoContent,deleted.StatusCode);
        Assert.Equal(HttpStatusCode.Created,await Create(false));
        using var row=JsonDocument.Parse(await http.GetByteArrayAsync($"{collection}/{operation:D}"));
        Assert.False(row.RootElement.GetProperty("enabled").GetBoolean());
        Assert.True(row.RootElement.GetProperty("serviceAccountsEnabled").GetBoolean());
    }

    [Fact]
    public async Task Vault_reservation_competes_with_the_writer_at_the_original_key()
    {
        await using var vault = new VaultFixture();
        await vault.StartAsync();
        var transport = new DropAcknowledgement();
        using var http = new HttpClient(transport) { BaseAddress = vault.Endpoint };
        http.DefaultRequestHeaders.Add("X-Vault-Token", vault.Token);
        using var store = new VaultKv2SecretStore(vault.Endpoint, "fixture", vault.Token, allowInsecureLoopback: true);
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            foreach (var order in new[] { "cancel-first", "write-first", "concurrent" })
            {
                var binding = new VaultSecretBinding(Guid.NewGuid(), Guid.NewGuid(), "challenge", new string('a', 64));
                var tenant = Guid.NewGuid();
                var path = $"{binding.OperationId:N}/{binding.GenerationId:N}/{binding.Purpose}";
                async Task<bool> Reserve(Guid? claimedTenant = null)
                {
                    using var response = await http.PostAsJsonAsync($"v1/fixture/data/{path}", new {
                        options = new { cas = 0 }, data = new { cancellation = true, tenant = claimedTenant ?? tenant, binding.OperationId,
                            binding.GenerationId, binding.Purpose, binding.Fingerprint }
                    });
                    Assert.Contains(response.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.BadRequest });
                    return response.IsSuccessStatusCode;
                }
                Task<VaultCreateResult> Write() => store.CreateAsync(binding, key, default);
                if (order == "cancel-first")
                {
                    transport.DropNextSuccess = true;
                    await Assert.ThrowsAsync<HttpRequestException>(() => Reserve());
                }
                var reservation = order == "write-first" ? null : Reserve();
                if (order == "cancel-first") await reservation!;
                var write = Write();
                if (order == "write-first") await write;
                reservation ??= Reserve();
                var reserved = await reservation;
                if (order == "cancel-first")
                {
                    Assert.False(reserved);
                    using var observed = JsonDocument.Parse(await http.GetByteArrayAsync($"v1/fixture/data/{path}?version=1"));
                    reserved = observed.RootElement.GetProperty("data").GetProperty("data").GetProperty("cancellation").GetBoolean();
                }
                Assert.NotEqual(reserved, await write == VaultCreateResult.Created);
                if (order != "concurrent") Assert.Equal(order == "cancel-first", reserved);
                if (reserved)
                {
                    // Recover by reading the winner even when the original success response is unavailable.
                    Assert.False(await Reserve(Guid.NewGuid()));
                    Assert.False(await Reserve());
                    using var row = JsonDocument.Parse(await http.GetByteArrayAsync($"v1/fixture/data/{path}?version=1"));
                    var marker = row.RootElement.GetProperty("data").GetProperty("data");
                    Assert.True(marker.GetProperty("cancellation").GetBoolean());
                    Assert.Equal(tenant, marker.GetProperty("tenant").GetGuid());
                    Assert.Equal(binding.OperationId, marker.GetProperty("operationId").GetGuid());
                    Assert.Equal(binding.GenerationId, marker.GetProperty("generationId").GetGuid());
                    Assert.Equal(binding.Purpose, marker.GetProperty("purpose").GetString());
                    Assert.Equal(binding.Fingerprint, marker.GetProperty("fingerprint").GetString());
                    Assert.False(marker.TryGetProperty("key", out _));
                    using var retired = await http.PostAsJsonAsync($"v1/fixture/delete/{path}", new { versions = new[] { 1 } });
                    retired.EnsureSuccessStatusCode();
                }
                else
                {
                    await store.RetireExactAsync(binding, 1, default);
                }
                Assert.Equal(VaultCreateResult.Rejected, await Write());
            }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    [Fact]
    public async Task Keycloak_reservation_competes_for_the_same_client_and_stays_disabled()
    {
        await using var issuer = new KeycloakGateFixture();
        await issuer.StartAsync("https://receiver.example", default);
        var transport = new DropAcknowledgement();
        using var http = new HttpClient(transport) { BaseAddress = issuer.Endpoint };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issuer.AdminToken);
        const string collection = "admin/realms/fixture/clients";
        foreach (var order in new[] { "cancel-first", "write-first", "concurrent" })
        {
            var operation = Guid.NewGuid();
            var generation = Guid.NewGuid();
            var tenant = Guid.NewGuid();
            var name = KeycloakClientProvision.ClientIdFor(Guid.NewGuid(), generation, "https://receiver.example");
            async Task<HttpStatusCode> Create(bool reservation, Guid? claimedTenant = null, Guid? claimedGeneration = null)
            {
                using var response = await http.PostAsJsonAsync(collection, new {
                    id = operation, clientId = name, protocol = "openid-connect", enabled = false,
                    serviceAccountsEnabled = !reservation, standardFlowEnabled = false, directAccessGrantsEnabled = false,
                    attributes = new Dictionary<string, string> { ["crm.fixture.tenant"] = (claimedTenant ?? tenant).ToString(),
                        ["crm.fixture.generation"] = (claimedGeneration ?? generation).ToString(), ["crm.fixture.kind"] = reservation ? "reserved" : "writer" }
                });
                return response.StatusCode;
            }
            if (order == "cancel-first")
            {
                transport.DropNextSuccess = true;
                await Assert.ThrowsAsync<HttpRequestException>(() => Create(true));
            }
            var firstIsReservation = order != "write-first";
            var first = Create(firstIsReservation);
            if (order != "concurrent") await first;
            var second = Create(!firstIsReservation);
            var results = await Task.WhenAll(first, second);
            if (order == "cancel-first") Assert.All(results, status => Assert.Equal(HttpStatusCode.Conflict, status));
            else
            {
                Assert.Single(results, status => status == HttpStatusCode.Created);
                Assert.Single(results, status => status == HttpStatusCode.Conflict);
            }
            if (order == "write-first") Assert.Equal(HttpStatusCode.Created, results[0]);
            Assert.Equal(HttpStatusCode.Conflict, await Create(true, Guid.NewGuid(), Guid.NewGuid()));
            // Re-read the exact UUID after conflict or lost acknowledgement.
            using var row = JsonDocument.Parse(await http.GetByteArrayAsync($"{collection}/{operation:D}"));
            var client = row.RootElement;
            Assert.Equal(operation, client.GetProperty("id").GetGuid());
            Assert.Equal(name, client.GetProperty("clientId").GetString());
            Assert.False(client.GetProperty("enabled").GetBoolean());
            var attrs = client.GetProperty("attributes");
            Assert.Equal(tenant, attrs.GetProperty("crm.fixture.tenant").GetGuid());
            Assert.Equal(generation, attrs.GetProperty("crm.fixture.generation").GetGuid());
            var reserved = order == "cancel-first" || (results[0] == HttpStatusCode.Created ? firstIsReservation : !firstIsReservation);
            Assert.Equal(!reserved, client.GetProperty("serviceAccountsEnabled").GetBoolean());
            Assert.Equal(reserved ? "reserved" : "writer", attrs.GetProperty("crm.fixture.kind").GetString());
            Assert.Equal(HttpStatusCode.Conflict, await Create(false));
        }
    }

    private sealed class DropAcknowledgement() : DelegatingHandler(new HttpClientHandler())
    {
        internal bool DropNextSuccess { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (DropNextSuccess && response.IsSuccessStatusCode)
            {
                DropNextSuccess = false;
                response.Dispose();
                throw new HttpRequestException("Fixture discarded provider acknowledgement.");
            }
            return response;
        }
    }

}
