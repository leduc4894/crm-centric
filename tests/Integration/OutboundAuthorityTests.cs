using Integration.Fixtures;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class OutboundAuthorityTests : SecretStoreIntegrationFixture
{
    [Fact]
    public async Task Only_enrolled_operator_can_register_its_issuer_and_purpose()
    {
        var issuer = Guid.NewGuid();
        var candidate = Guid.NewGuid();
        var login = "outbound_operator_" + Guid.NewGuid().ToString("N");
        var settings = new NpgsqlConnectionStringBuilder(postgres.AdminConnectionString)
            { Username = login, Password = Guid.NewGuid().ToString("N"), Pooling = false };
        await using var admin = new NpgsqlConnection(postgres.AdminConnectionString);
        await admin.OpenAsync();
        await PostgresFixture.ExecuteAsync(admin, $"""
            CREATE ROLE {login} LOGIN PASSWORD '{settings.Password}';
            GRANT USAGE ON SCHEMA platform TO {login};
            GRANT CONNECT ON DATABASE {PostgresFixture.Quote(postgres.DatabaseName)} TO {login};
            GRANT EXECUTE ON FUNCTION platform.enroll_outbound_registration(uuid,uuid,text,uuid,uuid,text,text,text[],bytea,bigint,uuid) TO {login};
            """);
        await Sql("INSERT INTO integration.outbound_issuers(id,issuer) VALUES($1,'https://issuer.example/realm')", issuer);
        await Sql("""
            INSERT INTO integration.outbound_operator_scopes(login_oid,login_name,tenant_id,installation_id,purpose,issuer_id,staff_issuer,staff_subject)
            VALUES ($1::regrole::oid,$1,$2,$3,'panel',$4,'issuer','subject')
            """, login, tenant, installation, issuer);
        await using var op = new NpgsqlConnection(settings.ConnectionString);
        await op.OpenAsync();
        async Task<string?> Register(string purpose, Guid whichIssuer, string audience)
        {
            await using var cmd = new NpgsqlCommand("""
                SELECT platform.enroll_outbound_registration($1,$2,$3,$4,$5,'panel-one',$6,ARRAY['panel.read'],$7,1,$8)
                """, op);
            foreach (var v in new object[] { tenant, installation, purpose, whichIssuer, candidate, audience, key, Guid.NewGuid() })
                cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            return await cmd.ExecuteScalarAsync() as string;
        }
        Assert.Equal("OUTBOUND_ENROLLMENT_DENIED", await Register("action", issuer, "demo"));
        Assert.Equal("OUTBOUND_ENROLLMENT_DENIED", await Register("panel", Guid.NewGuid(), "demo"));
        Assert.Equal("OUTBOUND_ENROLLED", await Register("panel", issuer, "demo"));
        Assert.Equal("OUTBOUND_ENROLLED", await Register("panel", issuer, "demo"));
        Assert.Equal("OUTBOUND_ENROLLMENT_CONFLICT", await Register("panel", issuer, "other"));
    }

    [Fact]
    public async Task Registration_is_scoped_and_client_identity_cannot_be_reassigned()
    {
        var registration = Guid.NewGuid();
        var issuer = Guid.NewGuid();
        await Sql("INSERT INTO integration.outbound_issuers(id,issuer) VALUES($1,'https://issuer.example/realm')", issuer);
        const string insert = """
            INSERT INTO integration.outbound_registrations(id,tenant_id,installation_id,purpose,issuer_id,client_id,audience,scopes,receiver_key)
            VALUES($1,$2,$3,$4,$5,'isolated-panel','demo',ARRAY['panel.read'],$6)
            """;
        await Sql(insert, registration, tenant, installation, "panel", issuer, key);
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => Sql(insert, Guid.NewGuid(), tenant, installation, "action", issuer, key));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        foreach (var relation in new[] { "outbound_issuers", "outbound_registrations" })
        {
            Assert.Equal(false, await Sql("SELECT has_table_privilege($1,$2,'SELECT,INSERT,UPDATE,DELETE')",
                postgres.ApplicationRole, "integration." + relation));
        }
    }
}
