using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// This schema does not grant the capability to a production principal.
// The caller must disable client/server parameter logging before sending a nonce.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128210000_InstallationBootstrapCapability")]
public sealed class InstallationBootstrapCapability : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installation_bootstrap_permits ADD COLUMN nonce_hash bytea CHECK(nonce_hash IS NULL OR octet_length(nonce_hash)=32);
        CREATE FUNCTION platform.bootstrap_sensitive_logging_safe()
        RETURNS boolean LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS $f$
          SELECT current_setting('log_parameter_max_length')='0' AND current_setting('log_parameter_max_length_on_error')='0'
        $f$;
        CREATE FUNCTION platform.issue_installation_bootstrap_capability(p_tenant uuid,p_work uuid,p_token bigint,p_kind text,p_destination text,p_correlation uuid,p_nonce_hash bytea)
        RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_id uuid;
        BEGIN
          IF p_nonce_hash IS NULL OR octet_length(p_nonce_hash)<>32 OR NOT platform.bootstrap_sensitive_logging_safe() THEN RETURN NULL; END IF;
          v_id:=platform.issue_installation_bootstrap_permit(p_tenant,p_work,p_token,p_kind,p_destination,p_correlation);
          IF v_id IS NULL THEN RETURN NULL; END IF;
          UPDATE platform.installation_bootstrap_permits SET nonce_hash=p_nonce_hash WHERE tenant_id=p_tenant AND id=v_id;
          IF NOT FOUND THEN RAISE EXCEPTION 'bootstrap capability unavailable'; END IF;
          RETURN v_id;
        END $f$;
        CREATE FUNCTION platform.consume_installation_bootstrap_capability(p_tenant uuid,p_permit uuid,p_work uuid,p_token bigint,p_kind text,p_destination text,p_correlation uuid,p_nonce bytea)
        RETURNS TABLE(remaining_micros bigint,private_networks text[]) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_hash bytea; v_remaining bigint; v_networks text[];
        BEGIN
          IF p_tenant IS NULL OR p_permit IS NULL OR p_nonce IS NULL OR octet_length(p_nonce)<>32 OR NOT platform.bootstrap_sensitive_logging_safe() THEN RETURN; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT p.nonce_hash INTO v_hash FROM platform.installation_bootstrap_permits p WHERE p.tenant_id=p_tenant AND p.id=p_permit;
          IF v_hash IS NULL OR v_hash<>sha256(p_nonce) THEN RETURN; END IF;
          SELECT c.remaining_micros,c.private_networks INTO v_remaining,v_networks
            FROM platform.consume_installation_bootstrap_with_policy(p_tenant,p_permit,p_work,p_token,p_kind,p_destination,p_correlation) c;
          IF NOT FOUND THEN RETURN; END IF;
          IF NOT EXISTS(SELECT FROM platform.installation_bootstrap_permits p WHERE p.tenant_id=p_tenant AND p.id=p_permit AND p.nonce_hash=v_hash) THEN RETURN; END IF;
          RETURN QUERY SELECT v_remaining,v_networks;
        END $f$;
        REVOKE ALL ON FUNCTION platform.bootstrap_sensitive_logging_safe(),platform.issue_installation_bootstrap_capability(uuid,uuid,bigint,text,text,uuid,bytea),platform.consume_installation_bootstrap_capability(uuid,uuid,uuid,bigint,text,text,uuid,bytea) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'capability downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_bootstrap_permits IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_bootstrap_permits WHERE nonce_hash IS NOT NULL) THEN RAISE EXCEPTION 'bootstrap capability exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.consume_installation_bootstrap_capability(uuid,uuid,uuid,bigint,text,text,uuid,bytea);
        DROP FUNCTION platform.issue_installation_bootstrap_capability(uuid,uuid,bigint,text,text,uuid,bytea);
        DROP FUNCTION platform.bootstrap_sensitive_logging_safe();
        ALTER TABLE platform.installation_bootstrap_permits DROP COLUMN nonce_hash;
        """);
}
