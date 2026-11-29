using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Lease bookkeeping only; claims never authorize a challenge, secret or
// activation. Both functions remain ungranted pending the trusted worker.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128420000_InstallationActivationClaims")]
public sealed class InstallationActivationClaims : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.claim_installation_activation_work(p_tenant uuid)
        RETURNS TABLE(work_id uuid,claim_token bigint) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_work uuid;
        BEGIN
          IF p_tenant IS NULL THEN RAISE EXCEPTION 'tenant required'; END IF;
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'activation claim requires read committed'; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT w.id INTO v_work FROM platform.installation_work w JOIN platform.installations i ON i.tenant_id=w.tenant_id AND i.id=w.installation_id
            JOIN platform.installation_approvals a ON a.tenant_id=i.tenant_id AND a.installation_id=i.id AND a.approval_revision=i.active_approval_revision
            WHERE w.tenant_id=p_tenant AND i.phase='activating' AND a.approved_at>clock_timestamp()-interval '24 hours' AND w.attempt<12
              AND ((w.state='pending' AND w.next_attempt_at<=clock_timestamp()) OR (w.state='leased' AND w.lease_until<=clock_timestamp()))
            ORDER BY w.next_attempt_at,w.id FOR UPDATE OF i SKIP LOCKED LIMIT 1;
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY UPDATE platform.installation_work w SET state='leased',attempt=w.attempt+1,claim_token=w.claim_token+1,lease_until=clock_timestamp()+interval '60 seconds'
            WHERE w.tenant_id=p_tenant AND w.id=v_work AND w.attempt<12
              AND ((w.state='pending' AND w.next_attempt_at<=clock_timestamp()) OR (w.state='leased' AND w.lease_until<=clock_timestamp())) RETURNING w.id,w.claim_token;
        END $f$;
        CREATE FUNCTION platform.heartbeat_installation_activation_work(p_tenant uuid,p_work uuid,p_token bigint)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF p_tenant IS NULL OR p_work IS NULL OR p_token IS NULL THEN RETURN false; END IF;
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'activation heartbeat requires read committed'; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          PERFORM i.id FROM platform.installations i JOIN platform.installation_work w ON w.tenant_id=i.tenant_id AND w.installation_id=i.id
            WHERE w.tenant_id=p_tenant AND w.id=p_work FOR UPDATE OF i;
          IF NOT FOUND THEN RETURN false; END IF;
          UPDATE platform.installation_work w SET lease_until=clock_timestamp()+interval '60 seconds'
            WHERE w.tenant_id=p_tenant AND w.id=p_work AND w.state='leased' AND w.claim_token=p_token AND w.lease_until>clock_timestamp()
              AND EXISTS(SELECT FROM platform.installations i JOIN platform.installation_approvals a ON a.tenant_id=i.tenant_id AND a.installation_id=i.id AND a.approval_revision=i.active_approval_revision
                WHERE i.tenant_id=w.tenant_id AND i.id=w.installation_id AND i.phase='activating' AND a.approved_at>clock_timestamp()-interval '24 hours');
          RETURN FOUND;
        END $f$;
        REVOKE ALL ON FUNCTION platform.claim_installation_activation_work(uuid),platform.heartbeat_installation_activation_work(uuid,uuid,bigint) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'activation claim downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_work IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations) THEN RAISE EXCEPTION 'installation data exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.heartbeat_installation_activation_work(uuid,uuid,bigint);
        DROP FUNCTION platform.claim_installation_activation_work(uuid);
        """);
}
