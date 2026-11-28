using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Bookkeeping only: this function neither resolves DNS nor authorizes a socket.
// It is ungranted until a trusted connector verifies every IP and pins the socket.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128170000_InstallationBootstrapConsumption")]
public sealed class InstallationBootstrapConsumption : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installation_bootstrap_permits ADD COLUMN consumed_at timestamptz;
        ALTER TABLE platform.installation_bootstrap_permits ADD CONSTRAINT installation_bootstrap_consumed_time CHECK
          (consumed_at IS NULL OR (consumed_at>=issued_at AND consumed_at<=expires_at));
        CREATE FUNCTION platform.consume_installation_bootstrap_permit(p_tenant uuid,p_permit uuid,p_work uuid,p_token bigint,p_kind text,p_destination text,p_correlation uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_url text; v_origin text; v_now timestamptz;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'bootstrap consumption requires read committed'; END IF;
          IF p_tenant IS NULL OR p_permit IS NULL OR p_work IS NULL OR p_token IS NULL OR p_kind IS NULL OR p_kind NOT IN ('manifest','sidecar')
            OR p_destination IS NULL OR p_correlation IS NULL THEN RETURN false; END IF;
          IF NOT platform.lock_installation_actor(p_tenant,p_work) THEN RETURN false; END IF;
          SELECT i.manifest_url INTO v_url FROM platform.installations i JOIN platform.installation_work w
            ON w.tenant_id=i.tenant_id AND w.installation_id=i.id
            WHERE w.tenant_id=p_tenant AND w.id=p_work AND i.phase='pending_manifest'
              AND i.created_at>clock_timestamp()-interval '24 hours' FOR UPDATE OF i;
          IF NOT FOUND THEN RETURN false; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.id=p_work
            AND w.state='leased' AND w.claim_token=p_token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          v_origin:=substring(v_url from '^(https://[^/]+)');
          IF v_origin IS NULL OR (p_kind='manifest' AND p_destination<>v_url) OR (p_kind='sidecar' AND p_destination<>v_url||'.sig.json') THEN RETURN false; END IF;
          PERFORM p.id FROM platform.installation_bootstrap_permits p WHERE p.tenant_id=p_tenant AND p.id=p_permit FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          v_now:=clock_timestamp();
          UPDATE platform.installation_bootstrap_permits p SET consumed_at=v_now
           WHERE p.tenant_id=p_tenant AND p.id=p_permit AND p.work_id=p_work AND p.claim_token=p_token
             AND p.kind=p_kind AND p.destination=p_destination AND p.correlation_id=p_correlation
             AND p.consumed_at IS NULL AND p.expires_at>v_now
             AND EXISTS(SELECT FROM platform.installation_egress_policy_history h WHERE h.revision=p.policy_revision
               AND h.content_hash=sha256(convert_to(array_to_json(h.allowed_origins)::text,'UTF8')) AND v_origin=ANY(h.allowed_origins));
          RETURN FOUND;
        END $f$;
        REVOKE ALL ON FUNCTION platform.consume_installation_bootstrap_permit(uuid,uuid,uuid,bigint,text,text,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'bootstrap consumption downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_bootstrap_permits IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_bootstrap_permits WHERE consumed_at IS NOT NULL) THEN
              RAISE EXCEPTION 'consumed bootstrap permits exist; use a forward fix';
            END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.consume_installation_bootstrap_permit(uuid,uuid,uuid,bigint,text,text,uuid);
        ALTER TABLE platform.installation_bootstrap_permits DROP CONSTRAINT installation_bootstrap_consumed_time;
        ALTER TABLE platform.installation_bootstrap_permits DROP COLUMN consumed_at;
        """);
}
