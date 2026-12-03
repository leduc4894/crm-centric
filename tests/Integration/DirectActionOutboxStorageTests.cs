using Npgsql;
using Platform.Infrastructure.Persistence;
using Xunit;

namespace Integration;

public sealed class DirectActionOutboxStorageTests() : DefinitionEndpointFixture(durableCommits: true)
{
    [Fact]
    public async Task MigrationUpgradeWithExistingRowsAndRestrictedRoles()
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString);
        await owner.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT relrowsecurity, relforcerowsecurity FROM pg_class WHERE oid='integration.direct_action_outbox'::regclass",owner);
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync()); Assert.True(reader.GetBoolean(0)); Assert.True(reader.GetBoolean(1));
        await reader.DisposeAsync();
        await using var app = new NpgsqlConnection(db.ApplicationConnectionString); await app.OpenAsync();
        await using var forbidden = new NpgsqlCommand("SELECT count(*) FROM integration.direct_action_outbox",app);
        var error = await Assert.ThrowsAsync<PostgresException>(() => forbidden.ExecuteScalarAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege,error.SqlState);
    }
    [Theory]
    [InlineData("direct_action_outbox", false)]
    [InlineData("direct_action_outbox", true)]
    [InlineData("direct_action_attempt", false)]
    [InlineData("direct_action_attempt", true)]
    public async Task RoleValidationRejectsMissingForcedRlsOrDirectPrivilege(string table, bool grant)
    {
        await using var owner = new NpgsqlConnection(db.MigrationConnectionString); await owner.OpenAsync();
        var role = new NpgsqlCommandBuilder().QuoteIdentifier(db.ApplicationRole);
        var sql = grant ? $"GRANT SELECT ON integration.{table} TO {role}" : $"ALTER TABLE integration.{table} NO FORCE ROW LEVEL SECURITY";
        await using var change = new NpgsqlCommand(sql,owner); await change.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoleGrants.ValidateAsync(owner,db.ApplicationRole,default,requireContactSchema:true));
    }
}
