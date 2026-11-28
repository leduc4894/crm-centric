using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128050000_InstallationWorkClaims")]
public sealed class InstallationWorkClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.claim_installation_work(p_tenant uuid)
        RETURNS TABLE(work_id uuid, claim_token bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE selected_work uuid;
        BEGIN
            IF p_tenant IS NULL THEN RAISE EXCEPTION 'tenant required'; END IF;
            IF current_setting('transaction_isolation') <> 'read committed' THEN
                RAISE EXCEPTION 'installation claim requires read committed isolation';
            END IF;
            PERFORM set_config('crm.tenant_id',p_tenant::text,true);
            -- Every lifecycle writer must acquire installation before work.
            SELECT w.id INTO selected_work FROM platform.installation_work w
                JOIN platform.installations i ON i.tenant_id=w.tenant_id AND i.id=w.installation_id
                WHERE w.tenant_id=p_tenant AND w.attempt < 12
                  AND i.phase='pending_manifest' AND i.created_at > clock_timestamp()-interval '24 hours'
                  AND ((w.state='pending' AND w.next_attempt_at <= clock_timestamp())
                    OR (w.state='leased' AND w.lease_until <= clock_timestamp()))
                ORDER BY w.next_attempt_at,w.id FOR UPDATE OF i SKIP LOCKED LIMIT 1;
            IF selected_work IS NULL THEN RETURN; END IF;
            RETURN QUERY
            UPDATE platform.installation_work w
               SET state='leased', attempt=w.attempt+1, claim_token=w.claim_token+1,
                   lease_until=clock_timestamp()+interval '60 seconds'
              WHERE w.tenant_id=p_tenant AND w.id=selected_work AND w.attempt < 12
                AND ((w.state='pending' AND w.next_attempt_at <= clock_timestamp())
                  OR (w.state='leased' AND w.lease_until <= clock_timestamp()))
              RETURNING w.id,w.claim_token;
        END $f$;
        CREATE FUNCTION platform.heartbeat_installation_work(p_tenant uuid,p_work uuid,p_token bigint)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF p_tenant IS NULL OR p_work IS NULL OR p_token IS NULL THEN RETURN false; END IF;
            IF current_setting('transaction_isolation') <> 'read committed' THEN
                RAISE EXCEPTION 'installation heartbeat requires read committed isolation';
            END IF;
            PERFORM set_config('crm.tenant_id',p_tenant::text,true);
            PERFORM i.id FROM platform.installations i JOIN platform.installation_work w
              ON w.tenant_id=i.tenant_id AND w.installation_id=i.id
              WHERE w.tenant_id=p_tenant AND w.id=p_work FOR UPDATE OF i;
            IF NOT FOUND THEN RETURN false; END IF;
            UPDATE platform.installation_work w SET lease_until=clock_timestamp()+interval '60 seconds'
             WHERE w.tenant_id=p_tenant AND w.id=p_work AND w.state='leased'
               AND w.claim_token=p_token AND w.lease_until > clock_timestamp()
               AND EXISTS (SELECT FROM platform.installations i WHERE i.tenant_id=w.tenant_id
                   AND i.id=w.installation_id AND i.phase='pending_manifest'
                   AND i.created_at > clock_timestamp()-interval '24 hours');
            RETURN FOUND;
        END $f$;
        REVOKE ALL ON FUNCTION platform.claim_installation_work(uuid), platform.heartbeat_installation_work(uuid,uuid,bigint) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $body$ BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN
            RAISE EXCEPTION 'installation claim downgrade requires read committed isolation';
          END IF;
        END $body$;
        LOCK TABLE platform.installation_work IN ACCESS EXCLUSIVE MODE;
        DO $body$ DECLARE tenant_row record; BEGIN
          FOR tenant_row IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',tenant_row.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_work WHERE state='leased') THEN
              RAISE EXCEPTION 'installation lease exists; use a forward fix';
            END IF;
          END LOOP;
        END $body$;
        DROP FUNCTION platform.heartbeat_installation_work(uuid,uuid,bigint);
        DROP FUNCTION platform.claim_installation_work(uuid);
        """);
}
