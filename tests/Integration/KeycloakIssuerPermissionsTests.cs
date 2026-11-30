using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Integration.Fixtures;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class KeycloakIssuerPermissionsTests
{
    [Fact]
    public async Task Production_transport_refuses_worker_permission_delegation_before_contacting_issuer()
    {
        var origin = new Uri("https://issuer.example");
        using var adapter = KeycloakClientProvision.Create(origin, [origin.ToString().TrimEnd('/')], [],
            (_, _) => throw new Xunit.Sdk.XunitException("Disabled delegation performed DNS resolution"));
        var correlation = Guid.NewGuid();
        var denial = await Assert.ThrowsAsync<KeycloakClientProvisionException>(() =>
            adapter.GrantClientPermissionAsync("fixture", "fixture", Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), correlation, default));
        Assert.Equal("INSTALL_ISSUER_PERMISSION_DELEGATION_DISABLED", denial.Reason);
        Assert.Equal(correlation, denial.CorrelationId);
        var withoutCorrelation = await Assert.ThrowsAsync<KeycloakClientProvisionException>(() =>
            adapter.GrantClientPermissionAsync("fixture", "fixture", Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), Guid.Empty, default));
        Assert.NotEqual(Guid.Empty, withoutCorrelation.CorrelationId);
    }

    [Fact]
    public async Task Cancelled_preliminary_lookup_reports_unavailable_with_a_correlation()
    {
        using var adapter = KeycloakClientProvision.CreateLoopbackFixture(new Uri("http://127.0.0.1/"));
        var error = await Assert.ThrowsAsync<KeycloakClientProvisionException>(() =>
            adapter.GrantClientPermissionAsync("fixture", "fixture", Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), Guid.Empty, new CancellationToken(canceled: true)));
        Assert.Equal("INSTALL_ISSUER_PERMISSION_SERVER_UNAVAILABLE", error.Reason);
        Assert.NotEqual(Guid.Empty, error.CorrelationId);
    }

    [Fact]
    public async Task Restricted_creator_cannot_manage_disabled_registration_or_access_another_client()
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
        var clientId="probe-"+Guid.NewGuid().ToString("N");
        var deterministicId=Guid.NewGuid().ToString("D");
        using var registration=await limited.PostAsJsonAsync("realms/fixture/clients-registrations/default",new { id=deterministicId,clientId,enabled=false,protocol="openid-connect",publicClient=false });
        Assert.Equal(HttpStatusCode.Created,registration.StatusCode);
        using var untrustedMapper=await limited.PostAsJsonAsync("realms/fixture/clients-registrations/default",new {
            clientId="mapper-"+Guid.NewGuid().ToString("N"),enabled=false,protocol="openid-connect",publicClient=false,
            protocolMappers=new[] { new { name="untrusted",protocol="openid-connect",protocolMapper="oidc-hardcoded-claim-mapper",config=new Dictionary<string,string> { ["claim.name"]="client_id",["claim.value"]="forged" } } }
        });
        Assert.Contains(untrustedMapper.StatusCode,new[] { HttpStatusCode.BadRequest,HttpStatusCode.Forbidden });
        using var registered=JsonDocument.Parse(await registration.Content.ReadAsByteArrayAsync());
        var registrationToken=registered.RootElement.GetProperty("registrationAccessToken").GetString();
        Assert.False(string.IsNullOrEmpty(registrationToken));
        using var owner=new HttpClient { BaseAddress=issuer.Endpoint };
        owner.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",registrationToken);
        using var own=await owner.GetAsync($"realms/fixture/clients-registrations/default/{clientId}");
        Assert.Equal(HttpStatusCode.Unauthorized,own.StatusCode);
        var uuid=registered.RootElement.GetProperty("id").GetString();
        Assert.Equal(deterministicId,uuid);
        using var enable=await admin.PutAsJsonAsync($"admin/realms/fixture/clients/{uuid}",new { enabled=true });
        Assert.Equal(HttpStatusCode.NoContent,enable.StatusCode);
        using var enabledOwn=await owner.GetAsync($"realms/fixture/clients-registrations/default/{clientId}");
        Assert.Equal(HttpStatusCode.OK,enabledOwn.StatusCode);
        using var cross=await owner.GetAsync($"realms/fixture/clients-registrations/default/{KeycloakGateFixture.GateClientId}");
        Assert.Contains(cross.StatusCode,new[] { HttpStatusCode.Unauthorized,HttpStatusCode.Forbidden });
        using var disable=await admin.PutAsJsonAsync($"admin/realms/fixture/clients/{uuid}",new { enabled=false });
        Assert.Equal(HttpStatusCode.NoContent,disable.StatusCode);
        using var enablePermissions=await admin.PutAsJsonAsync("admin/realms/fixture",new { adminPermissionsEnabled=true });
        Assert.Equal(HttpStatusCode.NoContent,enablePermissions.StatusCode);
        var permissions=await ClientUuid("admin-permissions");
        var prefix=$"admin/realms/fixture/clients/{permissions}/authz/resource-server";
        using var policy=await admin.PostAsJsonAsync(prefix+"/policy/user",new { name="issuer-service-account",logic="POSITIVE",users=new[] { accountId } });
        Assert.Equal(HttpStatusCode.Created,policy.StatusCode);
        using var grantClient=KeycloakClientProvision.CreateLoopbackFixture(issuer.Endpoint);
        await Assert.ThrowsAsync<KeycloakClientProvisionException>(() => grantClient.GrantClientPermissionAsync(issuer.AdminToken,"fixture",Guid.Parse(permissions),Guid.Parse(accountId!),Guid.Empty,Guid.NewGuid(),default));
        await Assert.ThrowsAsync<KeycloakClientProvisionException>(() => grantClient.GrantClientPermissionAsync(issuer.AdminToken,"fixture",Guid.Parse(permissions),Guid.Parse(accountId!),Guid.Parse(permissions),Guid.NewGuid(),default));
        var wrongServerCorrelation = Guid.NewGuid();
        var wrongServer = await Assert.ThrowsAsync<KeycloakClientProvisionException>(() =>
            grantClient.GrantClientPermissionAsync(issuer.AdminToken, "fixture", Guid.Parse(workerUuid),
                Guid.Parse(accountId!), Guid.Parse(uuid!), wrongServerCorrelation, default));
        Assert.Equal("INSTALL_ISSUER_PERMISSION_SERVER_INVALID", wrongServer.Reason);
        Assert.Equal(wrongServerCorrelation, wrongServer.CorrelationId);
        Assert.True(await grantClient.GrantClientPermissionAsync(issuer.AdminToken,"fixture",Guid.Parse(permissions),Guid.Parse(accountId!),Guid.Parse(uuid!),Guid.NewGuid(),default));
        var correlation=Guid.NewGuid();
        var duplicate=await Assert.ThrowsAsync<KeycloakClientProvisionException>(() => grantClient.GrantClientPermissionAsync(issuer.AdminToken,"fixture",Guid.Parse(permissions),Guid.Parse(accountId!),Guid.Parse(uuid!),correlation,default));
        Assert.Equal("INSTALL_ISSUER_PERMISSION_UNKNOWN",duplicate.Reason);
        Assert.Equal(correlation,duplicate.CorrelationId);
        var deterministicPolicy=$"crm-issuer-{Guid.Parse(accountId!):N}-{Guid.Parse(uuid!):N}";
        var deterministicPermission=$"crm-issuer-grant-{Guid.Parse(accountId!):N}-{Guid.Parse(uuid!):N}";
        using var policyLookup=JsonDocument.Parse(await admin.GetByteArrayAsync(prefix+"/policy/search?name="+deterministicPolicy));
        var policyId=policyLookup.RootElement.GetProperty("id").GetString();
        using var exactPolicy=JsonDocument.Parse(await admin.GetByteArrayAsync(prefix+"/policy/user/"+policyId));
        Assert.Equal(accountId,Assert.Single(exactPolicy.RootElement.GetProperty("users").EnumerateArray()).GetString());
        using var permissionLookup=JsonDocument.Parse(await admin.GetByteArrayAsync(prefix+"/permission/scope/search?name="+deterministicPermission));
        var permissionId=permissionLookup.RootElement.GetProperty("id").GetString();
        using var exactPermission=JsonDocument.Parse(await admin.GetByteArrayAsync(prefix+"/permission/scope/"+permissionId));
        Assert.Equal("Clients",exactPermission.RootElement.GetProperty("resourceType").GetString());
        using var linkedResources = JsonDocument.Parse(await admin.GetByteArrayAsync(
            $"{prefix}/policy/{permissionId}/resources"));
        Assert.Equal(uuid, Assert.Single(linkedResources.RootElement.EnumerateArray()).GetProperty("name").GetString());
        using var linkedPolicies = JsonDocument.Parse(await admin.GetByteArrayAsync(
            $"{prefix}/policy/{permissionId}/associatedPolicies"));
        Assert.Equal(policyId, Assert.Single(linkedPolicies.RootElement.EnumerateArray()).GetProperty("id").GetString());
        using var linkedScopes = JsonDocument.Parse(await admin.GetByteArrayAsync(
            $"{prefix}/policy/{permissionId}/scopes"));
        Assert.Equal(new[] { "manage", "view" }, linkedScopes.RootElement.EnumerateArray()
            .Select(scope => scope.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
        using var grantedOwn=await limited.GetAsync($"admin/realms/fixture/clients/{uuid}/client-secret");
        Assert.Equal(HttpStatusCode.OK,grantedOwn.StatusCode);
        using var deniedOther=await limited.GetAsync($"admin/realms/fixture/clients/{other}/client-secret");
        Assert.Equal(HttpStatusCode.Forbidden,deniedOther.StatusCode);
        using var escalate=await limited.PostAsJsonAsync(prefix+"/permission/scope",new { name="issuer-unauthorized-grant",resourceType="Clients",scopes=new[] { "view","manage" },resources=new[] { other },policies=new[] { "issuer-service-account" } });
        Assert.Equal(HttpStatusCode.Forbidden,escalate.StatusCode);
    }
}
