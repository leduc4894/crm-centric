using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Separate gate capability, so the gate and installation worker can have
// disjoint function grants. Does not grant authorization or register a route.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128660000_IntegrationGateTrustReader")]
public sealed class IntegrationGateTrustReader : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.gate_lock_installation_trust() RETURNS TABLE(revision bigint,snapshot bytea)
        LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS $f$
          SELECT p.revision,p.snapshot FROM platform.lock_installation_trust() p
        $f$;
        REVOKE ALL ON FUNCTION platform.gate_lock_installation_trust() FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'gate trust downgrade requires read committed'; END IF; END $b$;
        DROP FUNCTION platform.gate_lock_installation_trust();
        """);
}
