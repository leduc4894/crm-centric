using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Ungranted durable stages. A trusted worker must perform and verify actual
// issuer and Vault operations outside the transaction before recording stages.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128720000_InstallationDisableRevocationStages")]
public sealed class InstallationDisableRevocationStages : Migration
{
    private const string Actions="'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','installation.accepted','installation.egress_consent','installation.approved','installation.uninstalled','installation.vault_retirement_requested','installation.vault_retired','installation.credential_delivered','installation.disable_requested','installation.issuer_bound'";
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_disable_intents WHERE state<>'pending') THEN RAISE EXCEPTION 'unexpected disable state; use a forward migration'; END IF;
          END LOOP;
        END $b$;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}},'installation.issuer_revoked','installation.disabled'));
        ALTER TABLE platform.installation_disable_intents ADD COLUMN claim_token bigint NOT NULL DEFAULT 0,ADD COLUMN attempt integer NOT NULL DEFAULT 0,
          ADD COLUMN lease_until timestamptz,ADD COLUMN issuer_revoked_at timestamptz,ADD COLUMN vault_retired_at timestamptz;
        ALTER TABLE platform.installation_disable_intents ADD CONSTRAINT disable_lease_check CHECK(
          claim_token>=0 AND attempt BETWEEN 0 AND 12 AND ((state='revoking' AND lease_until IS NOT NULL AND claim_token>0) OR (state IN ('pending','completed') AND lease_until IS NULL)));
        CREATE FUNCTION platform.claim_installation_disable(p_tenant uuid,p_installation uuid,p_revision bigint)
        RETURNS TABLE(operation_id uuid,claim_token bigint,credential_operation uuid,generation_id uuid,fingerprint text,issuer text,client_id text,audience text,admin_origin text,realm text,client_uuid uuid,correlation_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR p_tenant IS NULL OR p_installation IS NULL OR p_revision IS NULL THEN RETURN; END IF;
          PERFORM set_config('synchronous_commit','on',true); PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          PERFORM i.id FROM platform.installations i WHERE i.tenant_id=p_tenant AND i.id=p_installation AND i.phase='disabled' AND i.revision>1 AND i.revision-1=p_revision FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY UPDATE platform.installation_disable_intents d SET state='revoking',claim_token=d.claim_token+1,attempt=d.attempt+1,
            lease_until=clock_timestamp()+interval '60 seconds',updated_at=clock_timestamp()
            FROM platform.installation_issuer_bindings b,platform.installation_credential_intents c,platform.installations i
            WHERE d.tenant_id=p_tenant AND d.installation_id=p_installation AND d.requested_revision=p_revision AND d.attempt<12
              AND (d.state='pending' OR (d.state='revoking' AND d.lease_until<=clock_timestamp()))
              AND i.tenant_id=d.tenant_id AND i.id=d.installation_id AND i.phase='disabled' AND i.active_approval_revision=d.approval_revision AND i.active_generation_id=d.generation_id
              AND b.tenant_id=d.tenant_id AND b.installation_id=d.installation_id AND b.approval_revision=d.approval_revision AND b.generation_id=d.generation_id
              AND c.tenant_id=d.tenant_id AND c.installation_id=d.installation_id AND c.approval_revision=d.approval_revision AND c.generation_id=d.generation_id
              AND c.state IN ('stored','vault_retiring','vault_retired') AND c.vault_version=1
            RETURNING d.operation_id,d.claim_token,c.operation_id,c.generation_id,c.binding_fingerprint,b.issuer,b.client_id,b.audience,b.admin_origin,b.realm,b.client_uuid,d.correlation_id;
        END $f$;
        CREATE FUNCTION platform.lock_installation_disable_lease(p_tenant uuid,p_operation uuid,p_token bigint)
        RETURNS TABLE(installation_id uuid,credential_operation uuid,generation_id uuid,client_uuid uuid,issuer_revoked_at timestamptz,vault_retired_at timestamptz,actor_issuer text,actor_subject text,correlation_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_installation uuid;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR p_tenant IS NULL OR p_operation IS NULL OR p_token IS NULL THEN RETURN; END IF;
          PERFORM set_config('synchronous_commit','on',true); PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT d.installation_id INTO v_installation FROM platform.installation_disable_intents d WHERE d.tenant_id=p_tenant AND d.operation_id=p_operation;
          IF NOT FOUND THEN RETURN; END IF;
          PERFORM i.id FROM platform.installations i WHERE i.tenant_id=p_tenant AND i.id=v_installation AND i.phase='disabled' FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY SELECT d.installation_id,c.operation_id,d.generation_id,b.client_uuid,d.issuer_revoked_at,d.vault_retired_at,d.actor_issuer,d.actor_subject,d.correlation_id
            FROM platform.installation_disable_intents d JOIN platform.installations i ON i.tenant_id=d.tenant_id AND i.id=d.installation_id
            JOIN platform.installation_issuer_bindings b ON b.tenant_id=d.tenant_id AND b.installation_id=d.installation_id AND b.generation_id=d.generation_id AND b.approval_revision=d.approval_revision
            JOIN platform.installation_credential_intents c ON c.tenant_id=d.tenant_id AND c.installation_id=d.installation_id AND c.generation_id=d.generation_id AND c.approval_revision=d.approval_revision
            WHERE d.tenant_id=p_tenant AND d.operation_id=p_operation AND d.state='revoking' AND d.claim_token=p_token AND d.lease_until>clock_timestamp()
              AND i.revision>1 AND i.revision-1=d.requested_revision AND i.active_approval_revision=d.approval_revision AND i.active_generation_id=d.generation_id FOR UPDATE OF d;
        END $f$;
        CREATE FUNCTION platform.mark_installation_issuer_revoked(t uuid,operation uuid,token bigint,p_client_uuid uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v record;
        BEGIN
          SELECT * INTO v FROM platform.lock_installation_disable_lease(t,operation,token);
          IF NOT FOUND OR v.client_uuid IS DISTINCT FROM p_client_uuid THEN RETURN false; END IF;
          UPDATE platform.installation_disable_intents d SET issuer_revoked_at=clock_timestamp(),updated_at=clock_timestamp()
            WHERE d.tenant_id=t AND d.operation_id=operation AND d.issuer_revoked_at IS NULL;
          IF FOUND THEN INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,v.actor_issuer,v.actor_subject,'installation.issuer_revoked',v.installation_id,'Issuer client disabled',v.correlation_id::text); END IF;
          RETURN true;
        END $f$;
        CREATE FUNCTION platform.begin_installation_vault_disable(t uuid,operation uuid,token bigint,credential uuid,generation uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v record; v_state text;
        BEGIN
          SELECT * INTO v FROM platform.lock_installation_disable_lease(t,operation,token);
          IF NOT FOUND OR v.issuer_revoked_at IS NULL OR v.credential_operation IS DISTINCT FROM credential OR v.generation_id IS DISTINCT FROM generation THEN RETURN false; END IF;
          UPDATE platform.installation_credential_intents c SET state='vault_retiring',updated_at=clock_timestamp()
            WHERE c.tenant_id=t AND c.operation_id=credential AND c.generation_id=generation AND c.state='stored' RETURNING c.state INTO v_state;
          IF FOUND THEN INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,v.actor_issuer,v.actor_subject,'installation.vault_retirement_requested',v.installation_id,'Vault challenge retirement requested',v.correlation_id::text); END IF;
          RETURN EXISTS(SELECT FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.operation_id=credential AND c.generation_id=generation AND c.state IN ('vault_retiring','vault_retired'));
        END $f$;
        CREATE FUNCTION platform.mark_installation_vault_retired(t uuid,operation uuid,token bigint,credential uuid,generation uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v record;
        BEGIN
          SELECT * INTO v FROM platform.lock_installation_disable_lease(t,operation,token);
          IF NOT FOUND OR v.issuer_revoked_at IS NULL OR v.credential_operation IS DISTINCT FROM credential OR v.generation_id IS DISTINCT FROM generation THEN RETURN false; END IF;
          UPDATE platform.installation_credential_intents c SET state='vault_retired',updated_at=clock_timestamp()
            WHERE c.tenant_id=t AND c.operation_id=credential AND c.generation_id=generation AND c.state='vault_retiring';
          IF FOUND THEN INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,v.actor_issuer,v.actor_subject,'installation.vault_retired',v.installation_id,'Vault challenge retired',v.correlation_id::text); END IF;
          IF NOT EXISTS(SELECT FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.operation_id=credential AND c.generation_id=generation AND c.state='vault_retired') THEN RETURN false; END IF;
          UPDATE platform.installation_disable_intents d SET vault_retired_at=coalesce(d.vault_retired_at,clock_timestamp()),updated_at=clock_timestamp() WHERE d.tenant_id=t AND d.operation_id=operation;
          RETURN true;
        END $f$;
        CREATE FUNCTION platform.finish_installation_disable(t uuid,operation uuid,token bigint)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v record;
        BEGIN
          SELECT * INTO v FROM platform.lock_installation_disable_lease(t,operation,token);
          IF NOT FOUND OR v.issuer_revoked_at IS NULL OR v.vault_retired_at IS NULL THEN RETURN false; END IF;
          UPDATE platform.installation_disable_intents d SET state='completed',lease_until=NULL,updated_at=clock_timestamp() WHERE d.tenant_id=t AND d.operation_id=operation;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,v.actor_issuer,v.actor_subject,'installation.disabled',v.installation_id,'Installation disabled after credential retirement',v.correlation_id::text);
          RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION platform.claim_installation_disable(uuid,uuid,bigint),platform.lock_installation_disable_lease(uuid,uuid,bigint),
          platform.mark_installation_issuer_revoked(uuid,uuid,bigint,uuid),platform.begin_installation_vault_disable(uuid,uuid,bigint,uuid,uuid),
          platform.mark_installation_vault_retired(uuid,uuid,bigint,uuid,uuid),platform.finish_installation_disable(uuid,uuid,bigint) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'disable stages downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_disable_intents,audit.entries IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_disable_intents) OR EXISTS(SELECT FROM audit.entries WHERE action IN ('installation.issuer_revoked','installation.disabled')) THEN RAISE EXCEPTION 'disable stages exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.finish_installation_disable(uuid,uuid,bigint);
        DROP FUNCTION platform.mark_installation_vault_retired(uuid,uuid,bigint,uuid,uuid);
        DROP FUNCTION platform.begin_installation_vault_disable(uuid,uuid,bigint,uuid,uuid);
        DROP FUNCTION platform.mark_installation_issuer_revoked(uuid,uuid,bigint,uuid);
        DROP FUNCTION platform.lock_installation_disable_lease(uuid,uuid,bigint);
        DROP FUNCTION platform.claim_installation_disable(uuid,uuid,bigint);
        ALTER TABLE platform.installation_disable_intents DROP CONSTRAINT disable_lease_check;
        ALTER TABLE platform.installation_disable_intents DROP COLUMN claim_token,DROP COLUMN attempt,DROP COLUMN lease_until,DROP COLUMN issuer_revoked_at,DROP COLUMN vault_retired_at;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}}));
        """);
}
