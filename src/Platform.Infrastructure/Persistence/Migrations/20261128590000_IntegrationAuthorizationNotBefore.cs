using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// No grants: the trusted gate must use this wrapper, not the legacy primitive.
// The receiver/issuer validation and allow effect are still separate requirements.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128590000_IntegrationAuthorizationNotBefore")]
public sealed class IntegrationAuthorizationNotBefore : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.reserve_integration_authorization_check_v2(p_tenant uuid,p_installation uuid,p_generation uuid,p_receiver uuid,p_check uuid,p_action_run uuid,p_action_id text,p_endpoint_hash bytea,p_hash bytea,p_not_before timestamptz,p_expiry timestamptz,p_correlation uuid)
        RETURNS TABLE(reserved_at timestamptz,decision_expires_at timestamptz,retain_until timestamptz)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_last timestamptz; v_now timestamptz;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR (p_not_before IS NOT NULL AND NOT isfinite(p_not_before)) THEN RETURN; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          SELECT c.last_seen INTO v_last FROM platform.integration_authorization_clock c WHERE c.singleton FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          v_now:=clock_timestamp();
          IF NOT isfinite(v_now) OR v_now<v_last OR (p_not_before IS NOT NULL AND p_not_before>v_now) THEN RETURN; END IF;
          UPDATE platform.integration_authorization_clock SET last_seen=v_now WHERE singleton;
          RETURN QUERY SELECT r.reserved_at,r.decision_expires_at,r.retain_until FROM platform.reserve_integration_authorization_check(
            p_tenant,p_installation,p_generation,p_receiver,p_check,p_action_run,p_action_id,p_endpoint_hash,p_hash,p_expiry,p_correlation) r;
        END $f$;
        REVOKE ALL ON FUNCTION platform.reserve_integration_authorization_check_v2(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,timestamptz,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'authorization time downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.integration_authorization_checks,platform.integration_authorization_clock IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.integration_authorization_checks) THEN RAISE EXCEPTION 'authorization reservations exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.reserve_integration_authorization_check_v2(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,timestamptz,uuid);
        """);
}
