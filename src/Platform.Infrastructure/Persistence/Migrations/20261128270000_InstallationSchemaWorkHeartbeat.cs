using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128270000_InstallationSchemaWorkHeartbeat")]
public sealed class InstallationSchemaWorkHeartbeat : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.heartbeat_installation_schema_work(p_tenant uuid,p_work uuid,p_token bigint)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF p_tenant IS NULL OR p_work IS NULL OR p_token IS NULL THEN RETURN false; END IF;
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'schema heartbeat requires read committed'; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          PERFORM i.id FROM platform.installations i JOIN platform.installation_work w
            ON w.tenant_id=i.tenant_id AND w.installation_id=i.id
            WHERE w.tenant_id=p_tenant AND w.id=p_work FOR UPDATE OF i;
          IF NOT FOUND THEN RETURN false; END IF;
          UPDATE platform.installation_work w SET lease_until=clock_timestamp()+interval '60 seconds'
            WHERE w.tenant_id=p_tenant AND w.id=p_work AND w.state='leased' AND w.claim_token=p_token
              AND w.lease_until>clock_timestamp() AND EXISTS (SELECT FROM platform.installations i
                WHERE i.tenant_id=w.tenant_id AND i.id=w.installation_id AND i.phase='fetching_schemas'
                  AND i.created_at>clock_timestamp()-interval '24 hours');
          RETURN FOUND;
        END $f$;
        REVOKE ALL ON FUNCTION platform.heartbeat_installation_schema_work(uuid,uuid,bigint) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'schema heartbeat downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_work IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations i JOIN platform.installation_work w ON w.tenant_id=i.tenant_id AND w.installation_id=i.id
              WHERE i.phase='fetching_schemas' AND w.state='leased') THEN RAISE EXCEPTION 'schema lease exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.heartbeat_installation_schema_work(uuid,uuid,bigint);
        """);
}
