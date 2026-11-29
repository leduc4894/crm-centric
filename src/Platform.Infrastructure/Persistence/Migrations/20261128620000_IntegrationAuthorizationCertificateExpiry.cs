using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// A reservation is not an authorization. The trusted future gate must derive
// peer expiry from the actual TLS connection and recheck it at commit/response.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128620000_IntegrationAuthorizationCertificateExpiry")]
public sealed class IntegrationAuthorizationCertificateExpiry : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.reserve_integration_authorization_check_v3(p_tenant uuid,p_installation uuid,p_generation uuid,p_receiver uuid,p_check uuid,p_action_run uuid,p_action_id text,p_endpoint_hash bytea,p_hash bytea,p_not_before timestamptz,p_expiry timestamptz,p_certificate_expiry timestamptz,p_correlation uuid)
        RETURNS TABLE(reserved_at timestamptz,decision_expires_at timestamptz,retain_until timestamptz)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_reserved timestamptz; v_decision timestamptz; v_retain timestamptz;
        BEGIN
          IF p_certificate_expiry IS NULL OR NOT isfinite(p_certificate_expiry) OR p_certificate_expiry<=clock_timestamp() THEN RETURN; END IF;
          SELECT r.reserved_at,r.decision_expires_at,r.retain_until INTO v_reserved,v_decision,v_retain
            FROM platform.reserve_integration_authorization_check_v2(p_tenant,p_installation,p_generation,p_receiver,p_check,p_action_run,p_action_id,p_endpoint_hash,p_hash,p_not_before,p_expiry,p_correlation) r;
          IF NOT FOUND OR p_certificate_expiry<=clock_timestamp() THEN RETURN; END IF;
          RETURN QUERY UPDATE platform.integration_authorization_checks c SET decision_expires_at=least(v_decision,p_certificate_expiry)
            WHERE c.tenant_id=p_tenant AND c.receiver_id=p_receiver AND c.check_id=p_check
              AND p_certificate_expiry>v_reserved
            RETURNING c.reserved_at,c.decision_expires_at,c.retain_until;
        END $f$;
        REVOKE ALL ON FUNCTION platform.reserve_integration_authorization_check_v3(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,timestamptz,timestamptz,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'authorization certificate downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.integration_authorization_checks IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.integration_authorization_checks) THEN RAISE EXCEPTION 'authorization reservations exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.reserve_integration_authorization_check_v3(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,timestamptz,timestamptz,uuid);
        """);
}
