using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Integration.Fixtures;
using Xunit;

namespace Integration;

public sealed class KeycloakIssuerPermissionsTests
{
    [Fact]
    public async Task Admin_scope_authenticates_but_create_client_role_cannot_use_admin_creation_or_read_other_secret()
    {
        await using var issuer=new KeycloakGateFixture();
        await issuer.StartAsync("https://receiver.example",default);
        using var admin=new HttpClient { BaseAddress=issuer.Endpoint };
        admin.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",issuer.AdminToken);
        var workerId="issuer-worker-"+Guid.NewGuid().ToString("N");
        var workerSecret=Guid.NewGuid().ToString("N");
        using var create=await admin.PostAsJsonAsync("admin/realms/fixture/clients",new {
            clientId=workerId,secret=workerSecret,enabled=true,protocol="openid-connect",publicClient=false,
            serviceAccountsEnabled=true,standardFlowEnabled=false,directAccessGrantsEnabled=false,fullScopeAllowed=true
        });
        Assert.Equal(HttpStatusCode.Created,create.StatusCode);
        var workerUuid=create.Headers.Location!.Segments.Last();
        using var account=JsonDocument.Parse(await admin.GetByteArrayAsync($"admin/realms/fixture/clients/{workerUuid}/service-account-user"));
        var accountId=account.RootElement.GetProperty("id").GetString();
        async Task<string> ClientUuid(string id)
        {
            using var found=JsonDocument.Parse(await admin.GetByteArrayAsync("admin/realms/fixture/clients?clientId="+Uri.EscapeDataString(id)));
            return Assert.Single(found.RootElement.EnumerateArray()).GetProperty("id").GetString()!;
        }
        var management=await ClientUuid("realm-management");
        var roles=new List<JsonElement>();
        foreach (var name in new[] { "create-client","view-clients" })
        {
            using var role=JsonDocument.Parse(await admin.GetByteArrayAsync($"admin/realms/fixture/clients/{management}/roles/{name}"));
            roles.Add(role.RootElement.Clone());
        }
        using var grant=await admin.PostAsJsonAsync($"admin/realms/fixture/users/{accountId}/role-mappings/clients/{management}",roles);
        Assert.Equal(HttpStatusCode.NoContent,grant.StatusCode);
        async Task<string> IssueToken()
        {
            using var response=await admin.PostAsync("realms/fixture/protocol/openid-connect/token",new FormUrlEncodedContent(new Dictionary<string,string> {
                ["grant_type"]="client_credentials",["client_id"]=workerId,["client_secret"]=workerSecret }));
            Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            using var token=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            return token.RootElement.GetProperty("access_token").GetString()!;
        }
        var other=await ClientUuid(KeycloakGateFixture.GateClientId);
        using var limited=new HttpClient { BaseAddress=issuer.Endpoint };
        limited.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await IssueToken());
        using (var before=await limited.GetAsync($"admin/realms/fixture/clients/{other}/client-secret"))
            Assert.Equal(HttpStatusCode.Unauthorized,before.StatusCode);

        using var allScopes=JsonDocument.Parse(await admin.GetByteArrayAsync("admin/realms/fixture/client-scopes"));
        var scope=allScopes.RootElement.EnumerateArray().Single(x => x.GetProperty("name").GetString()=="kc-admin-api").GetProperty("id").GetString();
        using var assign=await admin.PutAsync($"admin/realms/fixture/clients/{workerUuid}/default-client-scopes/{scope}",null);
        Assert.Equal(HttpStatusCode.NoContent,assign.StatusCode);
        limited.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",await IssueToken());
        using var otherSecret=await limited.GetAsync($"admin/realms/fixture/clients/{other}/client-secret");
        Assert.Equal(HttpStatusCode.Forbidden,otherSecret.StatusCode);
        using var attempted=await limited.PostAsJsonAsync("admin/realms/fixture/clients",new { clientId="probe-"+Guid.NewGuid().ToString("N"),enabled=false,protocol="openid-connect",publicClient=false });
        Assert.Equal(HttpStatusCode.Forbidden,attempted.StatusCode);
    }
}
