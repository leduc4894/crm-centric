using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// This claim does not authorize reads or network. It remains ungranted until
// the schema worker and its permit, retry and heartbeat boundaries are ready.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128260000_InstallationSchemaWorkClaims")]
public sealed class InstallationSchemaWorkClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.claim_installation_schema_work(p_tenant uuid)
        RETURNS TABLE(work_id uuid, claim_token bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE selected_work uuid;
        BEGIN
          IF p_tenant IS NULL THEN RAISE EXCEPTION 'tenant required'; END IF;
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'installation claim requires read committed isolation'; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT w.id INTO selected_work FROM platform.installation_work w
            JOIN platform.installations i ON i.tenant_id=w.tenant_id AND i.id=w.installation_id
            WHERE w.tenant_id=p_tenant AND w.attempt<12 AND i.phase='fetching_schemas'
              AND i.created_at>clock_timestamp()-interval '24 hours'
              AND ((w.state='pending' AND w.next_attempt_at<=clock_timestamp()) OR (w.state='leased' AND w.lease_until<=clock_timestamp()))
            ORDER BY w.next_attempt_at,w.id FOR UPDATE OF i SKIP LOCKED LIMIT 1;
          IF selected_work IS NULL THEN RETURN; END IF;
          RETURN QUERY UPDATE platform.installation_work w
            SET state='leased',attempt=w.attempt+1,claim_token=w.claim_token+1,lease_until=clock_timestamp()+interval '60 seconds'
            WHERE w.tenant_id=p_tenant AND w.id=selected_work AND w.attempt<12
              AND ((w.state='pending' AND w.next_attempt_at<=clock_timestamp()) OR (w.state='leased' AND w.lease_until<=clock_timestamp()))
            RETURNING w.id,w.claim_token;
        END $f$;
        REVOKE ALL ON FUNCTION platform.claim_installation_schema_work(uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installations,platform.installation_work IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'schema claim downgrade requires read committed'; END IF;
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations i JOIN platform.installation_work w ON w.tenant_id=i.tenant_id AND w.installation_id=i.id
              WHERE i.phase='fetching_schemas' AND w.state='leased') THEN RAISE EXCEPTION 'schema lease exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.claim_installation_schema_work(uuid);
        """);
}
