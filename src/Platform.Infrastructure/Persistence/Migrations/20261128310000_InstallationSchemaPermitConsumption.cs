using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Bookkeeping only: the connector must validate every DNS answer, durably
// commit consumption, enforce the remaining lifetime, and pin its socket.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128310000_InstallationSchemaPermitConsumption")]
public sealed class InstallationSchemaPermitConsumption : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installation_schema_permits ADD COLUMN consumed_at timestamptz;
        ALTER TABLE platform.installation_schema_permits ADD CONSTRAINT schema_permit_consumed_time CHECK
          (consumed_at IS NULL OR (consumed_at>=issued_at AND consumed_at<=expires_at));
        CREATE FUNCTION platform.consume_installation_schema_permit(p_tenant uuid,p_permit uuid,p_work uuid,p_token bigint,p_target_hash bytea,p_correlation uuid,p_nonce bytea)
        RETURNS TABLE(remaining_micros bigint,private_networks text[]) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_hash text; v_trust bigint; v_policy bigint; v_origin text; v_expiry timestamptz; v_now timestamptz; v_networks text[]; v_remaining bigint;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'schema consumption requires read committed'; END IF;
          IF p_tenant IS NULL OR p_permit IS NULL OR p_work IS NULL OR p_token IS NULL OR p_target_hash IS NULL OR octet_length(p_target_hash)<>32
            OR p_correlation IS NULL OR p_nonce IS NULL OR octet_length(p_nonce)<>32 OR NOT platform.bootstrap_sensitive_logging_safe() THEN RETURN; END IF;
          SELECT c.manifest_hash,c.trust_revision INTO v_hash,v_trust FROM platform.get_installation_schema_candidate(p_tenant,p_work,p_token) c;
          IF NOT FOUND THEN RETURN; END IF;
          PERFORM p.id FROM platform.installation_schema_permits p WHERE p.tenant_id=p_tenant AND p.id=p_permit FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          v_now:=clock_timestamp();
          UPDATE platform.installation_schema_permits p SET consumed_at=v_now
            WHERE p.tenant_id=p_tenant AND p.id=p_permit AND p.work_id=p_work AND p.claim_token=p_token
              AND p.target_hash=p_target_hash AND p.correlation_id=p_correlation AND p.nonce_hash=sha256(p_nonce)
              AND p.manifest_hash=v_hash AND p.trust_revision=v_trust AND p.consumed_at IS NULL AND p.expires_at>v_now
            RETURNING p.policy_revision,p.origin,p.expires_at INTO v_policy,v_origin,v_expiry;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT h.allowed_private_networks INTO v_networks FROM platform.installation_egress_policy_history h
            WHERE h.revision=v_policy AND v_origin=ANY(h.allowed_origins)
              AND h.profile_hash=sha256(convert_to(json_build_object('origins',h.allowed_origins,'privateNetworks',h.allowed_private_networks)::text,'UTF8'));
          IF NOT FOUND OR v_networks IS NULL THEN RETURN; END IF;
          v_remaining:=floor(extract(epoch FROM (v_expiry-clock_timestamp()))*1000000)::bigint;
          IF v_remaining<=0 OR v_remaining>5000000 THEN RETURN; END IF;
          RETURN QUERY SELECT v_remaining,v_networks;
        END $f$;
        REVOKE ALL ON FUNCTION platform.consume_installation_schema_permit(uuid,uuid,uuid,bigint,bytea,uuid,bytea) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'schema consumption downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_schema_permits IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_schema_permits WHERE consumed_at IS NOT NULL) THEN RAISE EXCEPTION 'consumed schema permits exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.consume_installation_schema_permit(uuid,uuid,uuid,bigint,bytea,uuid,bytea);
        ALTER TABLE platform.installation_schema_permits DROP CONSTRAINT schema_permit_consumed_time;
        ALTER TABLE platform.installation_schema_permits DROP COLUMN consumed_at;
        """);
}
