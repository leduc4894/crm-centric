using System.Net;
using System.Text.Json;
using Xunit;

namespace Integration;

public sealed class InstallationReceiptTests : DefinitionEndpointFixture
{
    private const string Path = "/api/v1/integrations/installations";
    private const string Body = """{"manifestUrl":"https://demo.example.net:443/manifest"}""";

    [Fact]
    public async Task Admission_requires_authorized_tenant_and_exact_idempotent_request()
    {
        string[] key = [Guid.NewGuid().ToString()];
        using var missing = await Send(HttpMethod.Post, Path, Body);
        await Problem(missing, HttpStatusCode.BadRequest, "INSTALL_REQUEST_KEY_INVALID");
        using var denied = await Send(HttpMethod.Post, Path, Body, subject: "agent", idempotencyKeys: key);
        await Problem(denied, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
        using var anonymous = await Send(HttpMethod.Post, Path, Body, anonymous: true, idempotencyKeys: key);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Send(HttpMethod.Post, Path, Body, idempotencyKeys: key)));
        try
        {
            foreach (var response in concurrent)
            {
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal(2, doc.RootElement.EnumerateObject().Count());
                Assert.Equal("discovered", doc.RootElement.GetProperty("state").GetString());
                Assert.Equal(Path + "/" + doc.RootElement.GetProperty("id").GetGuid(), response.Headers.Location!.OriginalString);
                Assert.Equal(concurrent[0].Headers.Location, response.Headers.Location);
            }
            using var conflict = await Send(HttpMethod.Post, Path, Body.Replace(":443", ""), idempotencyKeys: key);
            await Problem(conflict, HttpStatusCode.Conflict, "INSTALL_REQUEST_CONFLICT");
            using var foreign = await Send(HttpMethod.Post, Path, Body, subject: "other", selected: other.ToString(), idempotencyKeys: key);
            Assert.Equal(HttpStatusCode.Accepted, foreign.StatusCode);
            Assert.NotEqual(concurrent[0].Headers.Location, foreign.Headers.Location);
            Assert.Equal(1, await Count("integration.discovery_work", tenant));
        }
        finally { foreach (var response in concurrent) response.Dispose(); }
    }
}
