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

    [Fact]
    public async Task Pending_receipt_has_conditional_tenant_reads_and_repeatable_tombstone()
    {
        string[] key = [Guid.NewGuid().ToString()];
        using var admitted = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
        var path = admitted.Headers.Location!.OriginalString;
        using var get = await Send(HttpMethod.Get, path);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal("\"v1\"", get.Headers.ETag!.Tag);
        using var foreign = await Send(HttpMethod.Get, path, subject: "other", selected: other.ToString());
        await Problem(foreign, HttpStatusCode.NotFound, "NOT_FOUND");
        foreach (var method in new[] { HttpMethod.Patch, HttpMethod.Delete, HttpMethod.Post })
        {
            var target = method == HttpMethod.Post ? path + "/approvals" : path;
            using var missing = await Send(method, target);
            await Problem(missing, (HttpStatusCode)428, "PRECONDITION_REQUIRED");
            using var invalid = await Send(method, target, match: ["*"]);
            await Problem(invalid, HttpStatusCode.BadRequest, "PRECONDITION_INVALID");
            using var stale = await Send(method, target, match: ["\"v2\""]);
            await Problem(stale, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
            if (method != HttpMethod.Delete)
            {
                using var ineligible = await Send(method, target, match: ["\"v1\""]);
                await Problem(ineligible, HttpStatusCode.Conflict, "INSTALLATION_STATE_INVALID");
            }
        }
        using var deleted = await Send(HttpMethod.Delete, path, match: ["\"v1\""]);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var repeated = await Send(HttpMethod.Delete, path, match: ["\"v2\""]);
        Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);
        using var tombstone = await Send(HttpMethod.Get, path);
        Assert.Equal("\"v2\"", tombstone.Headers.ETag!.Tag);
        using var item = JsonDocument.Parse(await tombstone.Content.ReadAsStringAsync());
        Assert.Equal("uninstalled", item.RootElement.GetProperty("state").GetString());
        Assert.Equal(2, item.RootElement.EnumerateObject().Count());
        using var page = await Send(HttpMethod.Get, Path);
        using var list = JsonDocument.Parse(await page.Content.ReadAsStringAsync());
        Assert.Equal(item.RootElement.ToString(), list.RootElement.GetProperty("items")[0].ToString());
        using var replay = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
        Assert.Equal(await admitted.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
    }
}
