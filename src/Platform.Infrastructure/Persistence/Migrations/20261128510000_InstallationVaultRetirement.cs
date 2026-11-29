using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Vault retirement bookkeeping only; never evidence of receiver/IdP revocation.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128510000_InstallationVaultRetirement")]
public sealed class InstallationVaultRetirement : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ('tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','installation.accepted','installation.egress_consent','installation.approved','installation.uninstalled','installation.vault_retirement_requested','installation.vault_retired'));
        ALTER TABLE platform.installation_credential_intents DROP CONSTRAINT installation_credential_intents_state_check;
        ALTER TABLE platform.installation_credential_intents DROP CONSTRAINT installation_credential_intents_check;
        ALTER TABLE platform.installation_credential_intents ADD CONSTRAINT installation_credential_intents_state_check
          CHECK(state IN ('prepared','writing','stored','vault_retiring','vault_retired'));
        ALTER TABLE platform.installation_credential_intents ADD CONSTRAINT installation_credential_intents_check
          CHECK((state IN ('prepared','writing') AND vault_version IS NULL) OR (state IN ('stored','vault_retiring','vault_retired') AND vault_version IS NOT NULL AND vault_version=1));
        CREATE FUNCTION platform.begin_installation_vault_retirement(t uuid,installation uuid,operation uuid,iss text,sub text)
        RETURNS TABLE(generation uuid,fingerprint text,correlation uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR t IS DISTINCT FROM NULLIF(current_setting('crm.tenant_id',true),'')::uuid OR operation IS NULL THEN RETURN; END IF;
          IF NOT platform.lock_active_membership(iss,sub,t) OR NOT platform.lock_verified_staff(iss,sub)
            OR NOT EXISTS(SELECT FROM platform.memberships m WHERE m.tenant_id=t AND m.issuer=iss AND m.subject=sub AND m.status='active' AND m.role IN ('owner','admin')) THEN RETURN; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          PERFORM FROM platform.installations i WHERE i.tenant_id=t AND i.id=installation AND i.phase='activating' FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY UPDATE platform.installation_credential_intents c SET state='vault_retiring',updated_at=clock_timestamp()
            WHERE c.tenant_id=t AND c.installation_id=installation AND c.operation_id=operation AND c.state='stored' AND c.vault_version=1
            RETURNING c.generation_id,c.binding_fingerprint,c.correlation_id;
          IF NOT FOUND THEN RETURN; END IF;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            SELECT gen_random_uuid(),t,iss,sub,'installation.vault_retirement_requested',installation,'Vault challenge retirement requested',c.correlation_id::text
              FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.operation_id=operation;
        END $f$;
        CREATE FUNCTION platform.finish_installation_vault_retirement(t uuid,installation uuid,operation uuid,iss text,sub text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR t IS DISTINCT FROM NULLIF(current_setting('crm.tenant_id',true),'')::uuid OR operation IS NULL THEN RETURN false; END IF;
          IF NOT platform.lock_active_membership(iss,sub,t) OR NOT platform.lock_verified_staff(iss,sub)
            OR NOT EXISTS(SELECT FROM platform.memberships m WHERE m.tenant_id=t AND m.issuer=iss AND m.subject=sub AND m.status='active' AND m.role IN ('owner','admin')) THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          PERFORM FROM platform.installations i WHERE i.tenant_id=t AND i.id=installation AND i.phase='activating' FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          UPDATE platform.installation_credential_intents c SET state='vault_retired',updated_at=clock_timestamp()
            WHERE c.tenant_id=t AND c.installation_id=installation AND c.operation_id=operation AND c.state='vault_retiring' AND c.vault_version=1;
          IF NOT FOUND THEN RETURN false; END IF;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            SELECT gen_random_uuid(),t,iss,sub,'installation.vault_retired',installation,'Vault challenge version retired',c.correlation_id::text
              FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.operation_id=operation;
          RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION platform.begin_installation_vault_retirement(uuid,uuid,uuid,text,text),platform.finish_installation_vault_retirement(uuid,uuid,uuid,text,text) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installation_credential_intents, audit.entries IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'vault retirement downgrade requires read committed'; END IF;
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_credential_intents WHERE state IN ('vault_retiring','vault_retired')) OR EXISTS(SELECT FROM audit.entries WHERE action IN ('installation.vault_retirement_requested','installation.vault_retired')) THEN
              RAISE EXCEPTION 'vault retirement exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ('tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','installation.accepted','installation.egress_consent','installation.approved','installation.uninstalled'));
        DROP FUNCTION platform.begin_installation_vault_retirement(uuid,uuid,uuid,text,text);
        DROP FUNCTION platform.finish_installation_vault_retirement(uuid,uuid,uuid,text,text);
        ALTER TABLE platform.installation_credential_intents DROP CONSTRAINT installation_credential_intents_state_check;
        ALTER TABLE platform.installation_credential_intents DROP CONSTRAINT installation_credential_intents_check;
        ALTER TABLE platform.installation_credential_intents ADD CONSTRAINT installation_credential_intents_state_check CHECK(state IN ('prepared','writing','stored'));
        ALTER TABLE platform.installation_credential_intents ADD CONSTRAINT installation_credential_intents_check
          CHECK((state IN ('prepared','writing') AND vault_version IS NULL) OR (state='stored' AND vault_version IS NOT NULL AND vault_version=1));
        """);
}
