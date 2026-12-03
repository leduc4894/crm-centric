using System.Net;
using System.Text.Json;
using Integration.Fixtures;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectEventDispatchRoleTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task Dedicated_worker_can_claim_only_requested_tenant_without_table_access_and_app_is_denied()
    {
        using var response = await Send(HttpMethod.Post, "/api/v1/integrations/connections", "{\"name\":\"Synthetic\",\"baseUrl\":\"https://example.test\"}", scope: "integrations.install");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var connection = json.RootElement.GetProperty("id").GetGuid(); var inbox = Guid.NewGuid(); var workflow = Guid.NewGuid();
        var login = "dispatch_" + Guid.NewGuid().ToString("N"); var password = Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        {
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin, $"CREATE ROLE crm_direct_inbox_ingress NOLOGIN; CREATE ROLE crm_direct_event_dispatch NOLOGIN; CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT crm_direct_event_dispatch TO {PostgresFixture.Quote(login)}; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");
        }
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync(); await using var tx = await owner.BeginTransactionAsync();
            foreach (var (sql, values) in new (string, object[])[] {
                ("SELECT set_config('crm.tenant_id',$1,true)", [tenant.ToString()]),
                ("UPDATE integration.direct_connections SET state='active' WHERE tenant_id=$1 AND id=$2", [tenant, connection]),
                ("INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision) VALUES($1,$2,$3,$4,$4,1,'vault:v1:synthetic',1)", [tenant, inbox, connection, new byte[32]]),
                ("INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version) VALUES($1,$2,$3,1)", [tenant, inbox, workflow]) })
            { await using var setup = new NpgsqlCommand(sql, owner, tx); foreach(var value in values) setup.Parameters.AddWithValue(value); await setup.ExecuteNonQueryAsync(); }
            await tx.CommitAsync();
            await PostgresFixture.ExecuteAsync(owner, "GRANT USAGE ON SCHEMA platform TO crm_direct_event_dispatch; GRANT EXECUTE ON FUNCTION platform.dispatch_direct_event_claim(uuid,text,integer),platform.dispatch_direct_event_payload(uuid,uuid,uuid,integer,uuid),platform.dispatch_direct_event_complete(uuid,uuid,uuid,integer,uuid) TO crm_direct_event_dispatch");
        }
        await using var worker = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = login, Password = password }.ConnectionString); await worker.OpenAsync();
        await DirectEventDispatchRoleGrants.ValidateSelfAsync(worker, default);
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        { await owner.OpenAsync(); await PostgresFixture.ExecuteAsync(owner, "ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY"); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => DirectEventDispatchRoleGrants.ValidateSelfAsync(worker, default));
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        { await owner.OpenAsync(); await PostgresFixture.ExecuteAsync(owner, "ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY"); }
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, "ALTER ROLE crm_direct_event_dispatch CREATEDB"); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => DirectEventDispatchRoleGrants.ValidateSelfAsync(worker, default));
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, "ALTER ROLE crm_direct_event_dispatch NOCREATEDB; CREATE ROLE dispatch_elevated NOLOGIN CREATEROLE; GRANT dispatch_elevated TO crm_direct_event_dispatch"); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => DirectEventDispatchRoleGrants.ValidateSelfAsync(worker, default));
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, "REVOKE dispatch_elevated FROM crm_direct_event_dispatch; DROP ROLE dispatch_elevated"); }
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, $"GRANT crm_direct_inbox_ingress TO {PostgresFixture.Quote(login)}"); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => DirectEventDispatchRoleGrants.ValidateSelfAsync(worker, default));
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, $"REVOKE crm_direct_inbox_ingress FROM {PostgresFixture.Quote(login)}"); }
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, "CREATE ROLE dispatch_extra NOLOGIN; GRANT dispatch_extra TO crm_direct_event_dispatch WITH INHERIT FALSE, SET TRUE"); }
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        { await owner.OpenAsync(); await PostgresFixture.ExecuteAsync(owner, "CREATE FUNCTION platform.dispatch_privilege_test() RETURNS integer LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS 'SELECT 1'; REVOKE ALL ON FUNCTION platform.dispatch_privilege_test() FROM PUBLIC"); }
        foreach (var recipient in new[] { PostgresFixture.Quote(login), "dispatch_extra", "PUBLIC" })
        {
            await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
            { await owner.OpenAsync(); await PostgresFixture.ExecuteAsync(owner, $"GRANT EXECUTE ON FUNCTION platform.dispatch_privilege_test() TO {recipient}"); }
            await Assert.ThrowsAsync<InvalidOperationException>(() => DirectEventDispatchRoleGrants.ValidateSelfAsync(worker, default));
            await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
            { await owner.OpenAsync(); await PostgresFixture.ExecuteAsync(owner, $"REVOKE EXECUTE ON FUNCTION platform.dispatch_privilege_test() FROM {recipient}"); }
        }
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        { await owner.OpenAsync(); await PostgresFixture.ExecuteAsync(owner, "DROP FUNCTION platform.dispatch_privilege_test()"); }
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, "REVOKE dispatch_extra FROM crm_direct_event_dispatch; DROP ROLE dispatch_extra"); }
        await using (var foreign = new NpgsqlCommand("SELECT inbox_id FROM platform.dispatch_direct_event_claim($1,'worker',30)",worker)) { foreign.Parameters.AddWithValue(Guid.NewGuid()); Assert.Null(await foreign.ExecuteScalarAsync()); }
        Guid token;
        await using (var claim = new NpgsqlCommand("SELECT inbox_id,workflow_id,lease_token FROM platform.dispatch_direct_event_claim($1,'worker',30)",worker))
        { claim.Parameters.AddWithValue(tenant); await using var rows = await claim.ExecuteReaderAsync(); Assert.True(await rows.ReadAsync()); Assert.Equal(inbox,rows.GetGuid(0)); Assert.Equal(workflow,rows.GetGuid(1)); token=rows.GetGuid(2); }
        await using (var payload = new NpgsqlCommand("SELECT ciphertext FROM platform.dispatch_direct_event_payload($1,$2,$3,1,$4)",worker))
        { payload.Parameters.AddWithValue(tenant);payload.Parameters.AddWithValue(inbox);payload.Parameters.AddWithValue(workflow);payload.Parameters.AddWithValue(token); Assert.Equal("vault:v1:synthetic",await payload.ExecuteScalarAsync()); }
        await using (var wrong = new NpgsqlCommand("SELECT ciphertext FROM platform.dispatch_direct_event_payload($1,$2,$3,1,$4)",worker))
        { wrong.Parameters.AddWithValue(Guid.NewGuid());wrong.Parameters.AddWithValue(inbox);wrong.Parameters.AddWithValue(workflow);wrong.Parameters.AddWithValue(token); Assert.Null(await wrong.ExecuteScalarAsync()); }
        await using (var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(db.AdminConnectionString) { Username = login, Password = password }.ConnectionString))
        {
            var dispatch = new DirectEventDispatch(source, restrictedWorker: true);
            var stored = await dispatch.ReadPayloadAsync(tenant, new TriggerLease(inbox,workflow,1,token), default);
            Assert.NotNull(stored); Assert.Equal("vault:v1:synthetic",stored!.Ciphertext);
            Assert.False(await dispatch.CompleteAsync(tenant,inbox,workflow,1,token,null,default));
            Assert.True(await dispatch.CompleteAsync(tenant,inbox,workflow,1,token,new TriggerReceipt(tenant,inbox,workflow,1),default));
        }
        await using (var denied = new NpgsqlCommand("SELECT count(*) FROM integration.direct_event_inbox",worker))
        { var error=await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteScalarAsync()); Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState); }
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        { await owner.OpenAsync(); await PostgresFixture.ExecuteAsync(owner, $"GRANT SELECT ON integration.direct_event_inbox TO {PostgresFixture.Quote(login)}"); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => DirectEventDispatchRoleGrants.ValidateSelfAsync(worker, default));
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        await using var forbidden = new NpgsqlCommand("SELECT * FROM platform.dispatch_direct_event_claim($1,'worker',30)",app); forbidden.Parameters.AddWithValue(tenant);
        var failure=await Assert.ThrowsAsync<PostgresException>(()=>forbidden.ExecuteReaderAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,failure.SqlState);
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        { await owner.OpenAsync(); await PostgresFixture.ExecuteAsync(owner, $"REVOKE SELECT ON integration.direct_event_inbox FROM {PostgresFixture.Quote(login)}; ALTER TABLE integration.direct_event_work NO FORCE ROW LEVEL SECURITY"); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => DirectEventDispatchRoleGrants.ValidateSelfAsync(worker, default));
        await using (var owner = new NpgsqlConnection(db.MigrationConnectionString))
        { await owner.OpenAsync(); await PostgresFixture.ExecuteAsync(owner, "ALTER TABLE integration.direct_event_work FORCE ROW LEVEL SECURITY; DROP FUNCTION platform.dispatch_direct_event_payload(uuid,uuid,uuid,integer,uuid)"); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => DirectEventDispatchRoleGrants.ValidateSelfAsync(worker, default));
        await DirectInboxAppRoleGrants.ValidateSelfAsync(app, default);
        await using (var admin = new NpgsqlConnection(db.AdminConnectionString))
        { await admin.OpenAsync(); await PostgresFixture.ExecuteAsync(admin, $"GRANT crm_direct_event_dispatch TO {PostgresFixture.Quote(db.ApplicationRole)}"); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => DirectInboxAppRoleGrants.ValidateSelfAsync(app, default));
    }
}
