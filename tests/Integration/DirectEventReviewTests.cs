using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class DirectEventReviewTests() : DefinitionEndpointFixture(durableCommits: true)
{
    private const string Path = "/api/v1/integrations/event-reviews";
    private const string Scope = "integrations.install";

    [Fact]
    public async Task ReviewListRequiresActiveAdminAndContactRead()
    {
        using var anonymous = await Send(HttpMethod.Get, Path, anonymous: true);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var agent = await Send(HttpMethod.Get, Path, subject: "agent", scope: Scope);
        await Problem(agent, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
        using var noScope = await Send(HttpMethod.Get, Path);
        await Problem(noScope, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
        using var admin = await Send(HttpMethod.Get, Path, subject: "admin", scope: Scope);
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
    }

    [Theory]
    [InlineData("outsider")]
    [InlineData("revoked")]
    public async Task MissingOrRevokedMembershipDenied(string subject)
    {
        using var response = await Send(HttpMethod.Get, Path, subject: subject, scope: Scope);
        await Problem(response, HttpStatusCode.Forbidden, "TENANT_ACCESS_DENIED");
    }

    [Fact]
    public async Task NoSubscriptionAppearsInListAndResponseContainsNoRawPayloadOrSecret()
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        await using var seed = new NpgsqlCommand("""
            SELECT set_config('crm.tenant_id',@t::text,false);
            INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state)
                VALUES(@t,@c,'test','https://example.test','active');
            INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema)
                VALUES(@t,@c,1,'mailto:person@example.test','registered.person@example.test','/email','{}');
            INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision)
                SELECT @t,b,@c,sha256(convert_to(b::text,'UTF8')),sha256('body'),1,'sensitive-fixture',1 FROM unnest(@ids) b;
            UPDATE integration.direct_event_projection_work SET state='review',
                occurred_at_text=CASE WHEN inbox_id=@first THEN '2026-12-03T00:00:00.000000002Z' ELSE '2026-12-03T23:59:00.000000001+23:59' END
                WHERE tenant_id=@t;
            UPDATE integration.direct_event_projection_work SET candidate_id=@contact,candidate_version=11
                WHERE tenant_id=@t AND inbox_id<>@first;
            """, owner);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        seed.Parameters.AddWithValue("t", tenant);
        seed.Parameters.AddWithValue("c", Guid.NewGuid());
        seed.Parameters.AddWithValue("ids", new[] { first, second });
        var contact = Guid.NewGuid();
        seed.Parameters.AddWithValue("contact", contact);
        seed.Parameters.AddWithValue("first", first);
        await seed.ExecuteNonQueryAsync();
        using var page = await Send(HttpMethod.Get, Path + "?limit=1", scope: Scope);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.True(page.Headers.CacheControl?.NoStore);
        using var doc = JsonDocument.Parse(await page.Content.ReadAsStringAsync());
        var item = Assert.Single(doc.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(first, item.GetProperty("inboxId").GetGuid());
        Assert.Equal(new[] { "connectionId","inboxId","occurredAt","source","state","type" },
            item.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var source = item.GetProperty("source").GetString();
        var type = item.GetProperty("type").GetString();
        Assert.Matches("^source-[a-f0-9]{32}$", source!);
        Assert.Matches("^type-[a-f0-9]{32}$", type!);
        Assert.DoesNotContain("person@example.test", doc.RootElement.GetRawText());
        var cursor = doc.RootElement.GetProperty("nextCursor").GetString();
        using var foreign = await Send(HttpMethod.Get, Path + "?cursor=" + cursor, selected: other.ToString(), subject: "other", scope: Scope);
        await Problem(foreign, HttpStatusCode.BadRequest, "CURSOR_INVALID");
        // The signed anchor remains usable when a rotation removes the first item from review.
        await using var rotate = new NpgsqlCommand("UPDATE integration.direct_event_inbox SET ciphertext='rotated' WHERE tenant_id=$1 AND id=$2", owner);
        rotate.Parameters.AddWithValue(tenant);
        rotate.Parameters.AddWithValue(first);
        await rotate.ExecuteNonQueryAsync();
        using var next = await Send(HttpMethod.Get, Path + "?cursor=" + cursor, scope: Scope);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        using var last = JsonDocument.Parse(await next.Content.ReadAsStringAsync());
        var lastItem = Assert.Single(last.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(source, lastItem.GetProperty("source").GetString());
        Assert.Equal(type, lastItem.GetProperty("type").GetString());
        Assert.Equal(second, lastItem.GetProperty("inboxId").GetGuid());
        Assert.Equal(contact, lastItem.GetProperty("candidate").GetProperty("contactId").GetGuid());
        Assert.Equal(11, lastItem.GetProperty("candidate").GetProperty("version").GetInt64());

        seed.Parameters["t"].Value = other;
        seed.Parameters["c"].Value = Guid.NewGuid();
        await seed.ExecuteNonQueryAsync();
        using var otherPage = await Send(HttpMethod.Get, Path + "?limit=1", selected: other.ToString(), subject: "other", scope: Scope);
        Assert.Equal(HttpStatusCode.OK, otherPage.StatusCode);
        using var otherDoc = JsonDocument.Parse(await otherPage.Content.ReadAsStringAsync());
        var otherItem = Assert.Single(otherDoc.RootElement.GetProperty("items").EnumerateArray());
        Assert.NotEqual(source, otherItem.GetProperty("source").GetString());
        Assert.NotEqual(type, otherItem.GetProperty("type").GetString());
    }
}
