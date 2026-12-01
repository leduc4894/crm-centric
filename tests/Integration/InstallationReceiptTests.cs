using System.Net;
using System.Text.Json;
using Npgsql;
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

    [Fact]
    public async Task Discovery_failure_and_uninstall_fence_each_other_on_the_installation_revision()
    {
        foreach (bool deleteFirst in new[] { true, false })
        {
            using var admitted = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: [Guid.NewGuid().ToString()]);
            var path = admitted.Headers.Location!.OriginalString;
            var id = Guid.Parse(path.Split('/')[^1]);
            if (deleteFirst)
            {
                using var deletion = await Send(HttpMethod.Delete, path, match: ["\"v1\""]);
                Assert.Equal(HttpStatusCode.NoContent, deletion.StatusCode);
            }
            await using var dbConnection = new NpgsqlConnection(db.MigrationConnectionString);
            await dbConnection.OpenAsync();
            await using var tx = await dbConnection.BeginTransactionAsync();
            await using var setting = new NpgsqlCommand("SELECT set_config('crm.tenant_id',@t,true)", dbConnection, tx);
            setting.Parameters.AddWithValue("t", tenant.ToString());
            await setting.ExecuteNonQueryAsync();
            await using var finish = new NpgsqlCommand("SELECT platform.fail_install_discovery(@t,@i,1,'MANIFEST_SIGNATURE_INVALID','test-correlation')", dbConnection, tx);
            finish.Parameters.AddWithValue("t", tenant);
            finish.Parameters.AddWithValue("i", id);
            Assert.Equal(!deleteFirst, await finish.ExecuteScalarAsync());
            await tx.CommitAsync();
            using var detail = await Send(HttpMethod.Get, path);
            Assert.Equal("\"v2\"", detail.Headers.ETag!.Tag);
            using var item = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
            Assert.Equal(deleteFirst ? "uninstalled" : "discovery_failed", item.RootElement.GetProperty("state").GetString());
            if (!deleteFirst)
            {
                Assert.Equal("test-correlation", item.RootElement.GetProperty("correlationId").GetString());
                using var stale = await Send(HttpMethod.Delete, path, match: ["\"v1\""]);
                await Problem(stale, HttpStatusCode.PreconditionFailed, "VERSION_CONFLICT");
                using var deletion = await Send(HttpMethod.Delete, path, match: ["\"v2\""]);
                Assert.Equal(HttpStatusCode.NoContent, deletion.StatusCode);
            }
        }
    }

    [Fact]
    public async Task Commit_failure_returns_retryable_problem_and_retains_no_partial_acknowledgement()
    {
        const string inject = """
            CREATE FUNCTION integration.reject_test_commit() RETURNS trigger LANGUAGE plpgsql AS $f$
                BEGIN RAISE EXCEPTION 'test'; END $f$;
            CREATE CONSTRAINT TRIGGER reject_test_commit AFTER INSERT ON integration.discovery_work
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION integration.reject_test_commit();
            """;
        await using var connection = new NpgsqlConnection(db.MigrationConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(inject, connection);
        await command.ExecuteNonQueryAsync();
        string[] key = [Guid.NewGuid().ToString()];
        using var failed = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
        await Problem(failed, HttpStatusCode.ServiceUnavailable, "INSTALL_REQUEST_UNAVAILABLE");
        Assert.Null(failed.Headers.Location);
        foreach (var table in new[] { "integration.installations", "integration.discovery_work", "integration.install_requests" })
            Assert.Equal(0, await Count(table, tenant));
        command.CommandText = "DROP TRIGGER reject_test_commit ON integration.discovery_work";
        await command.ExecuteNonQueryAsync();
        using var replay = await Send(HttpMethod.Post, Path, Body, idempotencyKeys: key);
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
    }
}
