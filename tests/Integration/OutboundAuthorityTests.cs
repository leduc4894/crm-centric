using Integration.Fixtures;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class OutboundAuthorityTests : SecretStoreIntegrationFixture
{
    [Fact]
    public async Task Retirement_upgrade_preserves_preexisting_local_denial_and_refuses_lossy_downgrade()
    {
        await using var legacy = new PostgresFixture(durableCommits: true);
        await legacy.InitializeAsync();
        await using var connection = new NpgsqlConnection(legacy.MigrationConnectionString);
        await connection.OpenAsync();
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseNpgsql(connection, p => p.MigrationsHistoryTable(PlatformDbContext.HistoryTable, PlatformDbContext.HistorySchema)).Options);
        var migrator = context.GetService<IMigrator>();
        const string previous = "20261201045000_OutboundProofCutover";
        await migrator.MigrateAsync(previous);
        async Task<object?> LegacySql(string sql, params object[] values)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
            return await command.ExecuteScalarAsync();
        }
        await LegacySql("INSERT INTO platform.staff_bindings VALUES('issuer','subject','active','fixture')");
        await LegacySql("SELECT platform.create_tenant_with_owner($1,'Example','issuer','subject','test')", tenant);
        await LegacySql("SELECT set_config('crm.tenant_id',$1,false)", tenant.ToString());
        await LegacySql("INSERT INTO integration.installations(tenant_id,id) VALUES($1,$2)", tenant, installation);
        var issuer = Guid.NewGuid();
        await LegacySql("INSERT INTO integration.outbound_issuers(id,issuer) VALUES($1,'https://issuer.example/realm')", issuer);
        await LegacySql("""
            INSERT INTO integration.outbound_registrations(id,tenant_id,installation_id,purpose,issuer_id,client_id,audience,scopes,receiver_key)
            VALUES($1,$2,$3,'panel',$4,'prior','demo',ARRAY['panel.read'],$5)
            """, operation, tenant, installation, issuer, key);
        await LegacySql("""
            INSERT INTO integration.credential_bindings(tenant_id,installation_id,direction,key_id,status,operation_id,payload_mac,revoked_at)
            VALUES($1,$2,'outbound','legacy','revoked',$3,$4,clock_timestamp())
            """, tenant, installation, operation, key);
        await migrator.MigrateAsync("20261201046000_OutboundIssuerRetirement");
        Assert.Equal(operation, await LegacySql("SELECT registration_id FROM integration.outbound_retirements WHERE tenant_id=$1 AND attested_at IS NULL", tenant));
        var denial = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(previous));
        Assert.Equal("OUTBOUND_ENROLLMENT_ROLLBACK_FENCED", denial.MessageText);
        Assert.Equal(1L, await LegacySql("SELECT count(*) FROM integration.outbound_retirements WHERE tenant_id=$1", tenant));
        await migrator.MigrateAsync();
        Assert.Equal(1L, await LegacySql("SELECT count(*) FROM integration.outbound_retirements WHERE tenant_id=$1", tenant));
    }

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
        candidate = Guid.NewGuid();
        await Sql("""
            INSERT INTO integration.credential_bindings(tenant_id,installation_id,direction,key_id,status,operation_id,payload_mac,revoked_at)
            VALUES($1,$2,'outbound','retired-registration','revoked',$3,$4,clock_timestamp())
            """, tenant, installation, candidate, key);
        Assert.Equal("OUTBOUND_ENROLLMENT_INVALID", await Register("panel", issuer, "demo"));
        Assert.Equal("OUTBOUND_ENROLLMENT_INVALID", await Register("panel", issuer, "demo"));
        Assert.Equal(0L, await Sql("SELECT count(*) FROM integration.outbound_registrations WHERE id=$1", candidate));
        Assert.Equal(0L, await Sql("SELECT count(*) FROM integration.outbound_retirements WHERE registration_id=$1", candidate));
        candidate = Guid.NewGuid();
        await Sql("""
            INSERT INTO integration.credential_bindings(tenant_id,installation_id,direction,key_id,status,operation_id,payload_mac)
            VALUES($1,$2,'inbound','wrong-direction','pending',$3,$4)
            """, tenant, installation, candidate, key);
        Assert.Equal("OUTBOUND_ENROLLMENT_INVALID", await Register("panel", issuer, "demo"));
        Assert.Equal("OUTBOUND_ENROLLMENT_INVALID", await Register("panel", issuer, "demo"));
        Assert.Equal(0L, await Sql("SELECT count(*) FROM integration.outbound_registrations WHERE id=$1", candidate));
        candidate = Guid.NewGuid();
        Assert.Equal("OUTBOUND_ENROLLED", await Register("panel", issuer, "demo"));
        Assert.Equal("OUTBOUND_ENROLLED", await Register("panel", issuer, "demo"));
        Assert.Equal("OUTBOUND_ENROLLMENT_CONFLICT", await Register("panel", issuer, "other"));
        await PostgresFixture.ExecuteAsync(admin, $"""
            GRANT USAGE ON SCHEMA integration TO {login};
            GRANT UPDATE(disabled), SELECT(id) ON integration.outbound_registrations TO {login};
            """);
        await using var direct = new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,false)", op);
        direct.Parameters.AddWithValue(tenant.ToString());
        await direct.ExecuteScalarAsync();
        await using var read = new NpgsqlCommand("SELECT id FROM integration.outbound_registrations WHERE id=$1", op);
        read.Parameters.AddWithValue(candidate);
        Assert.Null(await read.ExecuteScalarAsync());
        await using var disable = new NpgsqlCommand("UPDATE integration.outbound_registrations SET disabled=true WHERE id=$1", op);
        disable.Parameters.AddWithValue(candidate);
        Assert.Equal(0, await disable.ExecuteNonQueryAsync());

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
