using System.Net;
using System.Text.Json;
using Xunit;

namespace Integration;

public sealed class DirectCredentialRouteFenceTests : DefinitionEndpointFixture
{
    [Fact]
    public async Task CredentialRoutesRemainClosedWithoutIndependentRestoreFence()
    {
        const string root="/api/v1/integrations/connections";
        using var created=await Send(HttpMethod.Post,root,"""{"name":"Connection","baseUrl":"https://example.test"}""",scope:"integrations.install");
        Assert.Equal(HttpStatusCode.Created,created.StatusCode);
        using var body=JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id=body.RootElement.GetProperty("id").GetGuid();
        var requests=new (HttpMethod Method,string Path)[]
        {
            (HttpMethod.Get,$"{root}/{id}/credentials"),
            (HttpMethod.Put,$"{root}/{id}/credentials/inbound-hmac"),
            (HttpMethod.Delete,$"{root}/{id}/credentials/inbound-hmac"),
            (HttpMethod.Post,$"{root}/{id}/credentials/inbound-hmac/test"),
            (HttpMethod.Get,$"{root}/{id}/credential-operations/{Guid.NewGuid()}")
        };
        foreach(var request in requests)
        {
            using var response=await Send(request.Method,request.Path,scope:"integrations.install");
            Assert.Equal(HttpStatusCode.NotFound,response.StatusCode);
        }
    }
}
