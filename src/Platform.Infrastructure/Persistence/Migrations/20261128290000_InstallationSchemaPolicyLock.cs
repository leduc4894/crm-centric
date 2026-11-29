using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Acquires the policy head after trust and before installation/work locks.
// The reader still grants no network permission and fails closed elsewhere.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128290000_InstallationSchemaPolicyLock")]
public sealed class InstallationSchemaPolicyLock : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ DECLARE definition text; updated text; BEGIN
          SELECT pg_get_functiondef('platform.get_installation_schema_candidate(uuid,uuid,bigint)'::regprocedure) INTO definition;
          updated:=replace(definition, 'SELECT h.revision INTO v_head FROM platform.installation_trust_head h WHERE h.singleton AND h.snapshot IS NOT NULL FOR SHARE;',
            'SELECT h.revision INTO v_head FROM platform.installation_trust_head h WHERE h.singleton AND h.snapshot IS NOT NULL FOR SHARE; IF NOT FOUND THEN RETURN; END IF; PERFORM h.revision FROM platform.installation_egress_policy_head h WHERE h.singleton FOR SHARE;');
          IF updated=definition THEN RAISE EXCEPTION 'schema candidate function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ DECLARE definition text; updated text; BEGIN
          SELECT pg_get_functiondef('platform.get_installation_schema_candidate(uuid,uuid,bigint)'::regprocedure) INTO definition;
          updated:=replace(definition, ' IF NOT FOUND THEN RETURN; END IF; PERFORM h.revision FROM platform.installation_egress_policy_head h WHERE h.singleton FOR SHARE;', '');
          IF updated=definition THEN RAISE EXCEPTION 'schema candidate function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        """);
}
