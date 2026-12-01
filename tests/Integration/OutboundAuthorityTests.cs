using Integration.Fixtures;
using Npgsql;
using Xunit;

namespace Integration;

public sealed class OutboundAuthorityTests : SecretStoreIntegrationFixture
{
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
