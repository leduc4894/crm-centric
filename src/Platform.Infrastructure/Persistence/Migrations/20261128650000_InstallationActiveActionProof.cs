using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Locked evidence only; no action authorization or execution grant.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128650000_InstallationActiveActionProof")]
public sealed class InstallationActiveActionProof : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ DECLARE definition text; updated text; BEGIN
          SELECT pg_get_functiondef('platform.lock_installation_activation_proof(uuid,uuid,text,text)'::regprocedure) INTO definition;
          updated:=replace(definition,'platform.lock_installation_activation_proof(', 'platform.lock_installation_action_proof(');
          updated:=replace(updated,'i.phase=''activating''','i.phase IN (''active'',''degraded'')');
          IF updated=definition OR position('i.phase=''activating''' in updated)>0 OR position('i.phase IN (''active'',''degraded'')' in updated)=0
            THEN RAISE EXCEPTION 'active action proof function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        REVOKE ALL ON FUNCTION platform.lock_installation_action_proof(uuid,uuid,text,text) FROM PUBLIC;
        CREATE FUNCTION platform.get_installation_action_actor(p_tenant uuid,p_installation uuid,p_generation uuid)
        RETURNS TABLE(actor_issuer text,actor_subject text) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR p_tenant IS NULL OR p_installation IS NULL OR p_generation IS NULL THEN RETURN; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          RETURN QUERY SELECT a.actor_issuer,a.actor_subject FROM platform.installations i
            JOIN platform.installation_approvals a ON a.tenant_id=i.tenant_id AND a.installation_id=i.id AND a.approval_revision=i.active_approval_revision
            WHERE i.tenant_id=p_tenant AND i.id=p_installation AND i.phase IN ('active','degraded') AND i.active_generation_id=p_generation;
        END $f$;
        REVOKE ALL ON FUNCTION platform.get_installation_action_actor(uuid,uuid,uuid) FROM PUBLIC;
        CREATE FUNCTION platform.get_installation_action_approval(p_tenant uuid,p_installation uuid,p_issuer text,p_subject text,p_generation uuid)
        RETURNS TABLE(approval_revision bigint,manifest_hash text,schema_hashes text[],granted_scopes text[],approved_origins text[])
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF p_generation IS NULL OR p_generation='00000000-0000-0000-0000-000000000000'::uuid THEN RETURN; END IF;
          PERFORM FROM platform.lock_installation_action_proof(p_tenant,p_installation,p_issuer,p_subject);
          IF NOT FOUND THEN RETURN; END IF;
          PERFORM c.operation_id FROM platform.installation_credential_intents c JOIN platform.installations i
            ON i.tenant_id=c.tenant_id AND i.id=c.installation_id AND i.active_approval_revision=c.approval_revision AND i.active_generation_id=c.generation_id
            WHERE i.tenant_id=p_tenant AND i.id=p_installation AND i.phase IN ('active','degraded') AND c.generation_id=p_generation
              AND c.state='stored' AND c.vault_version=1 FOR SHARE OF c;
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY SELECT a.approval_revision,a.manifest_hash,a.schema_hashes,a.granted_scopes,a.approved_origins
            FROM platform.installations i JOIN platform.installation_approvals a ON a.tenant_id=i.tenant_id AND a.installation_id=i.id AND a.approval_revision=i.active_approval_revision
            WHERE i.tenant_id=p_tenant AND i.id=p_installation AND i.phase IN ('active','degraded') AND i.active_generation_id=p_generation
              AND a.actor_issuer=p_issuer AND a.actor_subject=p_subject AND a.approved_at<=clock_timestamp();
        END $f$;
        REVOKE ALL ON FUNCTION platform.get_installation_action_approval(uuid,uuid,text,text,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'active action proof downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations WHERE phase IN ('active','degraded')) THEN RAISE EXCEPTION 'active installation exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.get_installation_action_approval(uuid,uuid,text,text,uuid);
        DROP FUNCTION platform.get_installation_action_actor(uuid,uuid,uuid);
        DROP FUNCTION platform.lock_installation_action_proof(uuid,uuid,text,text);
        """);
}
