using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128810000_InstallationIssuerTrustReader")]
public sealed class InstallationIssuerTrustReader : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.issuer_lock_installation_trust()
        RETURNS TABLE(revision bigint,snapshot bytea) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'issuer trust lock requires read committed'; END IF;
          RETURN QUERY SELECT h.revision,h.snapshot FROM platform.installation_trust_head h WHERE h.singleton AND h.snapshot IS NOT NULL FOR SHARE;
        END $f$;
        REVOKE ALL ON FUNCTION platform.issuer_lock_installation_trust() FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installation_issuer_provision_intents IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_issuer_provision_intents) THEN RAISE EXCEPTION 'issuer preparation data exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.issuer_lock_installation_trust();
        """);
}
