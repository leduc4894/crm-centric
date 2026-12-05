using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Integration.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Crm;
using Platform.Infrastructure.Secrets;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class DirectEventReviewTests() : DefinitionEndpointFixture(durableCommits: true)
{
    private const string Path = "/api/v1/integrations/event-reviews";
    private const string Scope = "integrations.install";

    [Theory]
    [InlineData(null, 428, "PRECONDITION_REQUIRED")]
    [InlineData("W/\"v1\"", 400, "PRECONDITION_INVALID")]
    public async Task MissingOrWeakIfMatchReturns428Or400(string? match, int status, string reason)
    {
        using var response = await Send(HttpMethod.Post, $"{Path}/{Guid.NewGuid()}/attach",
            JsonSerializer.Serialize(new { contactId = Guid.NewGuid() }), match: match is null ? null : [match], scope: Scope);
        await Problem(response, (HttpStatusCode)status, reason);
    }

    [Fact]
    public async Task UnauthorizedOperatorCannotAttach()
    {
        using var response = await Send(HttpMethod.Post, $"{Path}/{Guid.NewGuid()}/attach",
            JsonSerializer.Serialize(new { contactId = Guid.NewGuid() }), subject: "agent", match: ["\"v1\""], scope: Scope);
        await Problem(response, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
    }

    [Fact]
    public async Task HundredConcurrentConfirmationsCreateOneEntryAndAudit()
    {
        var inbox = Guid.NewGuid();
        var connection = Guid.NewGuid();
        var contact = Guid.NewGuid();
        await using var bao = new DirectInboxTransitFixture();
        await bao.InitializeAsync();
        var transit = new DirectInboxTransit(bao.encryptIdentity, bao.decryptIdentity);
        const string occurred = "2026-12-03T23:59:00.123456789+23:59";
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            source = "mailto:catalog@example.test",
            type = "registered.catalog@example.test",
            time = occurred,
            data = new { email = "MATCH@example.test", marker = "private-marker" }
        });
        var encrypted = await transit.EncryptAsync(tenant, connection, inbox, body, default);
        Assert.True(encrypted.Success);
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        async Task<object?> Sql(string sql, params object[] values)
        {
            await using var cmd = new NpgsqlCommand(sql, owner);
            foreach (var value in values) cmd.Parameters.AddWithValue(value);
            return await cmd.ExecuteScalarAsync();
        }
        await Sql("SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        await Sql("INSERT INTO integration.direct_connections(tenant_id,id,name,base_url,state) VALUES($1,$2,'fixture','https://example.test','active')", tenant, connection);
        await Sql("INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema) VALUES($1,$2,1,'mailto:catalog@example.test','registered.catalog@example.test','/email','{}')", tenant, connection);
        await Sql("INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$5,1,$6,1)",
            tenant, inbox, connection, new byte[32], SHA256.HashData(body), encrypted.Ciphertext!);
        await Sql("INSERT INTO crm.contacts(tenant_id,id,display_name,email) VALUES($1,$2,'Fixture','match@example.test')", tenant, contact);
        await Sql("UPDATE integration.direct_event_projection_work SET state='review',candidate_id=$3,candidate_version=1,occurred_at_text=$4,ciphertext_digest=sha256(convert_to($5,'UTF8')) WHERE tenant_id=$1 AND inbox_id=$2",
            tenant, inbox, contact, occurred, encrypted.Ciphertext!);
        using var review = await Send(HttpMethod.Get, Path, subject: "admin", scope: Scope);
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);
        var reviewJson = await review.Content.ReadAsStringAsync();
        Assert.DoesNotContain("match@example.test", reviewJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private-marker", reviewJson);
        Assert.DoesNotContain(encrypted.Ciphertext!, reviewJson);

        var store = new DirectEventTimelineStore(db.ApplicationConnectionString, transit.DecryptAsync);
        Task<AttachResult> Confirm(Guid id, long expected = 1) => store.AttachAsync(tenant, inbox, id, expected, Issuer, "owner", Guid.NewGuid().ToString(), default);

        using var unconfigured = await Send(HttpMethod.Post, $"{Path}/{inbox}/attach", JsonSerializer.Serialize(new { contactId = contact }), match: ["\"v1\""], scope: Scope);
        await Problem(unconfigured, HttpStatusCode.ServiceUnavailable, "EVENT_REVIEW_UNAVAILABLE");
        var foreignContact = Guid.NewGuid();
        await Sql("SELECT set_config('crm.tenant_id',$1,false)", other.ToString());
        await Sql("INSERT INTO crm.contacts(tenant_id,id,display_name,email) VALUES($1,$2,'Foreign','match@example.test')", other, foreignContact);
        await Sql("SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        Assert.Equal("NOT_FOUND", (await Confirm(foreignContact)).Reason);
        var foreign = await store.AttachAsync(other, inbox, contact, 1, Issuer, "other", "test", default);
        Assert.Equal("NOT_FOUND", foreign.Reason);
        await bao.bao.SealAsync();
        Assert.Equal("EVENT_REVIEW_UNAVAILABLE", (await Confirm(contact)).Reason);
        await bao.bao.UnsealAsync();
        var expired = new DirectEventTimelineStore(db.ApplicationConnectionString, async (t, c, i, cipher, ct) =>
        {
            var result = await transit.DecryptAsync(t, c, i, cipher, ct);
            await Sql("UPDATE integration.direct_event_projection_work SET attach_until=clock_timestamp() WHERE tenant_id=$1 AND inbox_id=$2", t, i);
            return result;
        });
        Assert.Equal("EVENT_REVIEW_UNAVAILABLE", (await expired.AttachAsync(tenant, inbox, contact, 1, Issuer, "owner", "test", default)).Reason);
        Assert.Equal("VERSION_CONFLICT", (await Confirm(contact, 2)).Reason);
        await Sql("UPDATE crm.contacts SET email='changed@example.test' WHERE tenant_id=$1 AND id=$2", tenant, contact);
        Assert.Equal("VERSION_CONFLICT", (await Confirm(contact)).Reason);
        var replacement = Guid.NewGuid();
        await Sql("INSERT INTO crm.contacts(tenant_id,id,display_name,email) VALUES($1,$2,'Replacement','match@example.test')", tenant, replacement);
        Assert.Equal("VERSION_CONFLICT", (await Confirm(replacement)).Reason);
        await Sql("UPDATE crm.contacts SET email=NULL WHERE tenant_id=$1 AND id=$2", tenant, replacement);
        await Sql("UPDATE crm.contacts SET email='match@example.test',deleted_at=now() WHERE tenant_id=$1 AND id=$2", tenant, contact);
        Assert.Equal("VERSION_CONFLICT", (await Confirm(contact)).Reason);
        await Sql("UPDATE crm.contacts SET deleted_at=NULL WHERE tenant_id=$1 AND id=$2", tenant, contact);
        using var changed = await Send(HttpMethod.Patch,$"/api/v1/contacts/{contact}",
            """{"email":"change-again@example.test"}""",match:["\"v1\""]);
        Assert.Equal(HttpStatusCode.OK,changed.StatusCode);
        using var restored = await Send(HttpMethod.Patch,$"/api/v1/contacts/{contact}",
            """{"email":"match@example.test"}""",match:["\"v2\""]);
        Assert.Equal(HttpStatusCode.OK,restored.StatusCode);
        Assert.Equal("\"v3\"",restored.Headers.ETag?.ToString());
        Assert.Equal("VERSION_CONFLICT",(await Confirm(contact,1)).Reason);
        await Sql("ALTER TABLE audit.entries ADD CONSTRAINT simulate_attachment_failure CHECK(action<>'event.attached')");
        Assert.Equal("EVENT_REVIEW_UNAVAILABLE", (await Confirm(contact,3)).Reason);
        Assert.Equal(0, await Count("crm.timeline_entries", tenant));
        Assert.Equal("review", await Sql("SELECT state FROM integration.direct_event_projection_work WHERE tenant_id=$1 AND inbox_id=$2", tenant, inbox));
        await Sql("ALTER TABLE audit.entries DROP CONSTRAINT simulate_attachment_failure");
        var entry = await ConfirmConcurrently(bao, inbox, contact);
        Assert.Equal(1, await Count("crm.timeline_entries", tenant));
        Assert.Equal(1L, await Sql("SELECT count(*) FROM audit.entries WHERE tenant_id=$1 AND target_id=$2 AND action='event.attached'", tenant, inbox));
        Assert.Equal(3L, await Sql("SELECT version FROM crm.contacts WHERE tenant_id=$1 AND id=$2", tenant, contact));
        Assert.Equal(2, await Count("outbox.events", tenant));
        Assert.Equal(true, await Sql("""
            SELECT (source,type,entry_kind,convert_from(summary,'UTF8'),occurred_at)=
                ('mailto:catalog@example.test','registered.catalog@example.test','external_event','External event',timestamptz '2026-12-03 00:00:00.123456+00')
            FROM crm.timeline_entries WHERE (tenant_id,inbox_id,contact_id,id)=($1,$2,$3,$4)
            """, tenant, inbox, contact, entry));
        using var timeline = await Send(HttpMethod.Get, $"/api/v1/contacts/{contact}/timeline");
        Assert.Equal(HttpStatusCode.OK, timeline.StatusCode);
        var page = await timeline.Content.ReadFromJsonAsync<JsonElement>();
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(occurred, item.GetProperty("occurredAt").GetString());
        Assert.Equal("External event", item.GetProperty("summary").GetString());
        Assert.DoesNotContain("match@example.test", item.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private-marker", item.GetRawText());
        foreach (var reader in new[] { "owner", "admin", "agent", "operator" })
        {
            using var response = await Send(HttpMethod.Get, $"/api/v1/contacts/{contact}/timeline", subject: reader);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var raw = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(raw);
            var visible = Assert.Single(document.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal("mailto:catalog@example.test", visible.GetProperty("source").GetString());
            Assert.Equal("registered.catalog@example.test", visible.GetProperty("type").GetString());
            Assert.DoesNotContain("match@example.test", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("private-marker", raw);
            Assert.DoesNotContain(encrypted.Ciphertext!, raw);
        }
        using var deniedReader = await Send(HttpMethod.Get, $"/api/v1/contacts/{contact}/timeline", subject: "outsider");
        await Problem(deniedReader, HttpStatusCode.Forbidden, "TENANT_ACCESS_DENIED");
        Assert.DoesNotContain("catalog@example.test", await deniedReader.Content.ReadAsStringAsync());
        using var foreignReader = await Send(HttpMethod.Get, $"/api/v1/contacts/{contact}/timeline", selected: other.ToString(), subject: "other");
        await Problem(foreignReader, HttpStatusCode.NotFound, "NOT_FOUND");
        Assert.DoesNotContain("catalog@example.test", await foreignReader.Content.ReadAsStringAsync());
        using var retry = await Send(HttpMethod.Post, $"{Path}/{inbox}/attach", JsonSerializer.Serialize(new { contactId = contact }), match: ["\"v1\""], scope: Scope);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        using var receipt = JsonDocument.Parse(await retry.Content.ReadAsStringAsync());
        Assert.Equal(entry, receipt.RootElement.GetProperty("timelineEntryId").GetGuid());
        using var conflict = await Send(HttpMethod.Post, $"{Path}/{inbox}/attach", JsonSerializer.Serialize(new { contactId = replacement }), match: ["\"v1\""], scope: Scope);
        await Problem(conflict, HttpStatusCode.Conflict, "EVENT_ALREADY_ATTACHED");
        foreach (var missing in new[] {foreignContact,Guid.NewGuid()})
        {
            using var absent=await Send(HttpMethod.Post,$"{Path}/{inbox}/attach",JsonSerializer.Serialize(new {contactId=missing}),match:["\"v1\""],scope:Scope);
            await Problem(absent,HttpStatusCode.NotFound,"NOT_FOUND");
            Assert.Equal("NOT_FOUND",await Sql("""
                SELECT reason FROM platform.finish_direct_attachment($1,$2,$3,1,$4,'owner','test',NULL,NULL,NULL,NULL)
                """,tenant,inbox,missing,Issuer));
        }
        await using var migration = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseNpgsql(owner,
            p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => migration.GetService<IMigrator>().MigrateAsync("20261201086200_DirectEventReviewList"));
        Assert.Equal("P0001", denied.SqlState);
        Assert.Equal("DIRECT_ACTION_LIST_ROLLBACK_UNSAFE", denied.MessageText);
        Assert.Equal(1, await Count("crm.timeline_entries", tenant));
    }

    private async Task<Guid> ConfirmConcurrently(DirectInboxTransitFixture bao, Guid inbox, Guid contact)
    {
        var directory = Directory.CreateTempSubdirectory("review-decrypt-");
        try
        {
            string WritePrivate(string name, string content)
            {
                var path = System.IO.Path.Combine(directory.FullName, name);
                using var file = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
                using var writer = new StreamWriter(file);
                writer.Write(content);
                return path;
            }
            using var admin = bao.bao.CreateOperatorClient();
            var role = await admin.GetFromJsonAsync<JsonElement>("v1/auth/approle/role/inbox-decrypt/role-id");
            using var request = new HttpRequestMessage(HttpMethod.Post, "v1/auth/approle/role/inbox-decrypt/secret-id");
            request.Headers.Add("X-Vault-Wrap-TTL", "5m");
            using var wrap = await admin.SendAsync(request);
            wrap.EnsureSuccessStatusCode();
            var wrapped = await wrap.Content.ReadFromJsonAsync<JsonElement>();
            await using var factory = new ApiFactory(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Platform"] = new NpgsqlConnectionStringBuilder(db.ApplicationConnectionString) { MaxPoolSize = 16 }.ConnectionString,
                ["Oidc:Issuer"] = Issuer,
                ["Oidc:MetadataAddress"] = new Uri(issuer.Issuer, ".well-known/openid-configuration").AbsoluteUri,
                ["DirectEvents:Review:BaoOrigin"] = bao.bao.Address.AbsoluteUri,
                ["DirectEvents:Review:DecryptRole"] = "inbox-decrypt",
                ["DirectEvents:Review:AuthorityFile"] = WritePrivate("ca", bao.bao.Authority.ExportCertificatePem()),
                ["DirectEvents:Review:DecryptWrapperFile"] = WritePrivate("wrapper", wrapped.GetProperty("wrap_info").GetProperty("token").GetString()!),
                ["DirectEvents:Review:DecryptRoleIdFile"] = WritePrivate("role-id", role.GetProperty("data").GetProperty("role_id").GetString()!)
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issuer.IssueToken(new() { Subject = "owner", Role = "owner", Scope = Scope }));
            client.DefaultRequestHeaders.Add("X-Tenant-Id", tenant.ToString());
            client.DefaultRequestHeaders.IfMatch.Add(new EntityTagHeaderValue("\"v3\""));
            async Task<Guid> Confirm(int index)
            {
                using var response = await client.PostAsJsonAsync($"{Path}/{inbox}/attach", new { contactId = contact });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                // Lose the first successful response before reading the receipt. Reconcile by replaying the request.
                if (index == 0)
                {
                    response.Dispose();
                    return await Confirm(-1);
                }
                var receipt = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(inbox, receipt.GetProperty("inboxId").GetGuid());
                Assert.Equal(contact, receipt.GetProperty("contactId").GetGuid());
                return receipt.GetProperty("timelineEntryId").GetGuid();
            }
            return Assert.Single((await Task.WhenAll(Enumerable.Range(0, 100).Select(Confirm))).Distinct());
        }
        finally { directory.Delete(true); }
    }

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
        using var denied = await Send(HttpMethod.Get, Path, subject: "agent", scope: Scope);
        await Problem(denied, HttpStatusCode.Forbidden, "INSUFFICIENT_SCOPE");
        Assert.DoesNotContain("person@example.test", await denied.Content.ReadAsStringAsync());
        using var page = await Send(HttpMethod.Get, Path + "?limit=1", subject: "admin", scope: Scope);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.True(page.Headers.CacheControl?.NoStore);
        using var doc = JsonDocument.Parse(await page.Content.ReadAsStringAsync());
        var item = Assert.Single(doc.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(first, item.GetProperty("inboxId").GetGuid());
        Assert.Equal(new[] { "connectionId","inboxId","occurredAt","source","state","type" },
            item.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var source = item.GetProperty("source").GetString();
        var type = item.GetProperty("type").GetString();
        Assert.Equal("mailto:person@example.test", source);
        Assert.Equal("registered.person@example.test", type);
        Assert.DoesNotContain("sensitive-fixture", doc.RootElement.GetRawText());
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
    }
}
