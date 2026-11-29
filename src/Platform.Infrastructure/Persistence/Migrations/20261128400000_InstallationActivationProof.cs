using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Ungranted evidence reader; no signature, provider or receiver proof is
// implied. The caller must reverify under the retained transaction locks.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128400000_InstallationActivationProof")]
public sealed class InstallationActivationProof : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ DECLARE definition text; updated text; BEGIN
          SELECT pg_get_functiondef('platform.lock_installation_approval_proof(uuid,uuid,text,text)'::regprocedure) INTO definition;
          updated:=replace(definition,'platform.lock_installation_approval_proof(', 'platform.lock_installation_activation_proof(');
          updated:=replace(updated,'i.phase=''pending_approval''','i.phase=''activating''');
          updated:=replace(updated,'s.schemas_verified AND s.sidecar_bytes IS NOT NULL',
            's.schemas_verified AND s.sidecar_bytes IS NOT NULL AND EXISTS(SELECT FROM platform.installation_approvals a WHERE a.tenant_id=i.tenant_id AND a.installation_id=i.id AND a.approval_revision=i.active_approval_revision AND a.actor_issuer=p_issuer AND a.actor_subject=p_subject AND a.manifest_hash=s.manifest_hash)');
          IF updated=definition OR position('i.phase=''pending_approval''' in updated)>0 OR position('a.approval_revision=i.active_approval_revision' in updated)=0 THEN RAISE EXCEPTION 'activation proof function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        REVOKE ALL ON FUNCTION platform.lock_installation_activation_proof(uuid,uuid,text,text) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'activation proof downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations) THEN RAISE EXCEPTION 'installation data exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.lock_installation_activation_proof(uuid,uuid,text,text);
        """);
}
