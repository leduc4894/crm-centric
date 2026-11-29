using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Narrow lookup; it does not authorize a network request or verify signatures.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128330000_InstallationSchemaCorrelation")]
public sealed class InstallationSchemaCorrelation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.get_installation_schema_correlation(p_tenant uuid,p_work uuid,p_token bigint)
        RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_correlation uuid;
        BEGIN
          PERFORM FROM platform.get_installation_schema_candidate(p_tenant,p_work,p_token);
          IF NOT FOUND THEN RETURN NULL; END IF;
          SELECT i.correlation_id INTO v_correlation FROM platform.installations i JOIN platform.installation_work w
            ON w.tenant_id=i.tenant_id AND w.installation_id=i.id WHERE w.tenant_id=p_tenant AND w.id=p_work;
          RETURN v_correlation;
        END $f$;
        REVOKE ALL ON FUNCTION platform.get_installation_schema_correlation(uuid,uuid,bigint) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'schema correlation downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_work IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations i WHERE i.phase='fetching_schemas') THEN RAISE EXCEPTION 'schema work exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.get_installation_schema_correlation(uuid,uuid,bigint);
        """);
}
