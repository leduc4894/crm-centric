using Integration.Fixtures;
using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectInboxIngressRoleTests() : DefinitionEndpointFixture(durableCommits:true)
{
    private const string Probe="platform.ingress_direct_inbox_probe(uuid,uuid,uuid,bigint,bytea,bytea,integer)";
    private const string Admit="platform.ingress_direct_inbox_admit(uuid,uuid,uuid,bigint,uuid,bytea,bytea,integer,text)";
    [Fact]
    public async Task Separate_login_can_only_use_guarded_wrapper_and_app_cannot_assume_it()
    {
        var login="ingress_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE crm_direct_inbox_ingress NOLOGIN; CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT crm_direct_inbox_ingress TO {PostgresFixture.Quote(login)}; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");
        }
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO crm_direct_inbox_ingress; GRANT EXECUTE ON FUNCTION {Probe},{Admit} TO crm_direct_inbox_ingress");
            await DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true);
        }
        await using var ingress=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString);await ingress.OpenAsync();
        await DirectInboxIngressRoleGrants.ValidateSelfAsync(ingress,default);
        await using(var call=new NpgsqlCommand("SELECT status FROM platform.ingress_direct_inbox_probe($1,$2,$3,1,$4,$5,1)",ingress))
        {foreach(var x in new object[]{tenant,Guid.NewGuid(),Guid.NewGuid(),new byte[32],new byte[32]})call.Parameters.AddWithValue(x);Assert.Equal("inactive",await call.ExecuteScalarAsync());}
        await using(var read=new NpgsqlCommand("SELECT count(*) FROM integration.direct_event_inbox",ingress))
        {var ex=await Assert.ThrowsAsync<PostgresException>(()=>read.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,ex.SqlState);}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"GRANT SELECT ON integration.direct_event_inbox TO {PostgresFixture.Quote(login)}");}
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectInboxIngressRoleGrants.ValidateSelfAsync(ingress,default));
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString);await app.OpenAsync();
        await using(var call=new NpgsqlCommand("SELECT status FROM platform.ingress_direct_inbox_probe($1,$2,$3,1,$4,$5,1)",app))
        {foreach(var x in new object[]{tenant,Guid.NewGuid(),Guid.NewGuid(),new byte[32],new byte[32]})call.Parameters.AddWithValue(x);var ex=await Assert.ThrowsAsync<PostgresException>(()=>call.ExecuteScalarAsync());Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,ex.SqlState);}
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"GRANT crm_direct_inbox_ingress TO {PostgresFixture.Quote(db.ApplicationRole)}");}
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await Assert.ThrowsAsync<InvalidOperationException>(()=>DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));}
    }
    [Theory]
    [InlineData("group_createdb")]
    [InlineData("group_createrole")]
    [InlineData("nested_createdb")]
    [InlineData("function_group")]
    [InlineData("function_public")]
    [InlineData("function_set_only")]
    public async Task Ingress_self_validation_rejects_privileged_reachable_roles_and_unapproved_security_definers(string change)
    {
        var login="ingress_"+Guid.NewGuid().ToString("N");var password=Guid.NewGuid().ToString("N");var nested="nested_"+Guid.NewGuid().ToString("N");
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {
            await admin.OpenAsync();
            await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE crm_direct_inbox_ingress NOLOGIN; CREATE ROLE {PostgresFixture.Quote(login)} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS; GRANT crm_direct_inbox_ingress TO {PostgresFixture.Quote(login)}; GRANT CONNECT ON DATABASE {PostgresFixture.Quote(db.DatabaseName)} TO {PostgresFixture.Quote(login)}");
        }
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,$"GRANT USAGE ON SCHEMA platform TO crm_direct_inbox_ingress; GRANT EXECUTE ON FUNCTION {Probe},{Admit} TO crm_direct_inbox_ingress");}
        await using var ingress=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.AdminConnectionString){Username=login,Password=password}.ConnectionString);await ingress.OpenAsync();
        await DirectInboxIngressRoleGrants.ValidateSelfAsync(ingress,default);
        if(change.StartsWith("function",StringComparison.Ordinal))
        {
            await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
            {await owner.OpenAsync();await PostgresFixture.ExecuteAsync(owner,"CREATE FUNCTION platform.synthetic_ingress_privileged() RETURNS int LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS 'SELECT 1'; REVOKE ALL ON FUNCTION platform.synthetic_ingress_privileged() FROM PUBLIC");}
            if(change=="function_set_only")
            {await using var admin=new NpgsqlConnection(db.AdminConnectionString);await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE {PostgresFixture.Quote(nested)} NOLOGIN; GRANT {PostgresFixture.Quote(nested)} TO {PostgresFixture.Quote(login)} WITH INHERIT FALSE, SET TRUE");}
            var recipient=change=="function_public"?"PUBLIC":change=="function_group"?"crm_direct_inbox_ingress":PostgresFixture.Quote(nested);
            await using var owner2=new NpgsqlConnection(db.MigrationConnectionString);await owner2.OpenAsync();await PostgresFixture.ExecuteAsync(owner2,$"GRANT EXECUTE ON FUNCTION platform.synthetic_ingress_privileged() TO {recipient}");
        }
        else
        {
            await using var admin=new NpgsqlConnection(db.AdminConnectionString);await admin.OpenAsync();
            var sql=change switch {
              "group_createdb"=>"ALTER ROLE crm_direct_inbox_ingress CREATEDB",
              "group_createrole"=>"ALTER ROLE crm_direct_inbox_ingress CREATEROLE",
              _=>$"CREATE ROLE {PostgresFixture.Quote(nested)} NOLOGIN CREATEDB; GRANT {PostgresFixture.Quote(nested)} TO {PostgresFixture.Quote(login)} WITH INHERIT FALSE, SET TRUE"};
            await PostgresFixture.ExecuteAsync(admin,sql);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectInboxIngressRoleGrants.ValidateSelfAsync(ingress,default));
    }
    [Theory]
    [InlineData("createdb")]
    [InlineData("createrole")]
    public async Task App_self_validation_rejects_administrative_flags_on_set_only_role(string privilege)
    {
        var nested="nested_"+Guid.NewGuid().ToString("N");
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,$"CREATE ROLE crm_direct_inbox_ingress NOLOGIN; CREATE ROLE {PostgresFixture.Quote(nested)} NOLOGIN {(privilege=="createdb"?"CREATEDB":"CREATEROLE")}; GRANT {PostgresFixture.Quote(nested)} TO {PostgresFixture.Quote(db.ApplicationRole)} WITH INHERIT FALSE, SET TRUE");}
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString);await app.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectInboxAppRoleGrants.ValidateSelfAsync(app,default));
    }
    [Theory]
    [InlineData("direct")]
    [InlineData("public")]
    [InlineData("column")]
    [InlineData("force_rls")]
    [InlineData("projection_read")]
    [InlineData("checkpoint_rls")]
    public async Task App_self_validation_rejects_inbox_bypass_and_rls_removal(string change)
    {
        await using(var admin=new NpgsqlConnection(db.AdminConnectionString))
        {await admin.OpenAsync();await PostgresFixture.ExecuteAsync(admin,"CREATE ROLE crm_direct_inbox_ingress NOLOGIN");}
        await using var app=new NpgsqlConnection(db.ApplicationConnectionString);await app.OpenAsync();
        await DirectInboxAppRoleGrants.ValidateSelfAsync(app,default);
        await using(var owner=new NpgsqlConnection(db.MigrationConnectionString))
        {
            await owner.OpenAsync();var target=PostgresFixture.Quote(db.ApplicationRole);
            var sql=change switch {
              "direct"=>$"GRANT SELECT ON integration.direct_event_inbox TO {target}",
              "public"=>"GRANT SELECT ON integration.direct_event_inbox TO PUBLIC",
              "projection_read"=>$"GRANT SELECT ON integration.direct_event_projection_work TO {target}",
              "checkpoint_rls"=>"ALTER TABLE integration.direct_projection_checkpoint NO FORCE ROW LEVEL SECURITY",
              "column"=>$"GRANT SELECT (ciphertext) ON integration.direct_event_inbox TO {target}",
              _=>"ALTER TABLE integration.direct_event_inbox NO FORCE ROW LEVEL SECURITY"};
            await PostgresFixture.ExecuteAsync(owner,sql);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DirectInboxAppRoleGrants.ValidateSelfAsync(app,default));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Role_validation_rejects_public_or_direct_wrapper_grants(bool isPublic)
    {
        await using var c=new NpgsqlConnection(db.MigrationConnectionString);await c.OpenAsync();var role=isPublic?"PUBLIC":PostgresFixture.Quote(db.ApplicationRole);
        await PostgresFixture.ExecuteAsync(c,$"GRANT EXECUTE ON FUNCTION {Probe} TO {role}");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DatabaseRoleGrants.ValidateAsync(c,db.ApplicationRole,default,requireContactSchema:true));
    }
}
