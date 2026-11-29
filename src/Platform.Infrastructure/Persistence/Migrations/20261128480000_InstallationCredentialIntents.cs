using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Durable metadata only. The caller must reverify the signed activation proof
// in the same transaction. No function is granted or registered here.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128480000_InstallationCredentialIntents")]
public sealed class InstallationCredentialIntents : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.installation_credential_intents (
          tenant_id uuid NOT NULL,operation_id uuid NOT NULL,installation_id uuid NOT NULL,work_id uuid NOT NULL,
          approval_revision bigint NOT NULL,generation_id uuid NOT NULL UNIQUE,purpose text NOT NULL CHECK(purpose='challenge'),
          binding_fingerprint text NOT NULL CHECK(binding_fingerprint ~ '^[a-f0-9]{64}$'),
          actor_issuer text NOT NULL,actor_subject text NOT NULL,correlation_id uuid NOT NULL,
          state text NOT NULL DEFAULT 'prepared' CHECK(state IN ('prepared','writing','stored')),vault_version bigint,
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(),updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY(tenant_id,operation_id),UNIQUE(tenant_id,installation_id,approval_revision,purpose),
          FOREIGN KEY(tenant_id,installation_id,approval_revision) REFERENCES platform.installation_approvals(tenant_id,installation_id,approval_revision) ON DELETE RESTRICT,
          FOREIGN KEY(tenant_id,work_id) REFERENCES platform.installation_work(tenant_id,id) ON DELETE RESTRICT,
          CHECK((state IN ('prepared','writing') AND vault_version IS NULL) OR (state='stored' AND vault_version IS NOT NULL AND vault_version=1))
        );
        ALTER TABLE platform.installation_credential_intents ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_credential_intents FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_credential_intents_tenant ON platform.installation_credential_intents
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_credential_intents FROM PUBLIC;

        CREATE FUNCTION platform.create_installation_credential_intent(p_tenant uuid,p_installation uuid,p_work uuid,p_token bigint,
          p_issuer text,p_subject text,p_operation uuid,p_generation uuid,p_fingerprint text,p_correlation uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_approval bigint;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' THEN RETURN false; END IF;
          IF p_tenant IS NULL OR p_installation IS NULL OR p_work IS NULL OR p_token IS NULL OR p_issuer IS NULL OR p_subject IS NULL
            OR p_operation IS NULL OR p_operation='00000000-0000-0000-0000-000000000000'::uuid
            OR p_generation IS NULL OR p_generation='00000000-0000-0000-0000-000000000000'::uuid
            OR p_correlation IS NULL OR p_correlation='00000000-0000-0000-0000-000000000000'::uuid
            OR p_fingerprint IS NULL OR p_fingerprint !~ '^[a-f0-9]{64}$' THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT a.approval_revision INTO v_approval FROM platform.get_installation_activation_approval(p_tenant,p_installation,p_issuer,p_subject) a;
          IF NOT FOUND THEN RETURN false; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.id=p_work AND w.installation_id=p_installation
            AND w.state='leased' AND w.claim_token=p_token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          INSERT INTO platform.installation_credential_intents(tenant_id,operation_id,installation_id,work_id,approval_revision,generation_id,purpose,binding_fingerprint,actor_issuer,actor_subject,correlation_id)
            VALUES(p_tenant,p_operation,p_installation,p_work,v_approval,p_generation,'challenge',p_fingerprint,p_issuer,p_subject,p_correlation)
            ON CONFLICT(tenant_id,installation_id,approval_revision,purpose) DO NOTHING;
          RETURN EXISTS(SELECT FROM platform.installation_credential_intents x WHERE x.tenant_id=p_tenant AND x.installation_id=p_installation
            AND x.approval_revision=v_approval AND x.work_id=p_work AND x.operation_id=p_operation AND x.generation_id=p_generation
            AND x.purpose='challenge' AND x.binding_fingerprint=p_fingerprint AND x.actor_issuer=p_issuer AND x.actor_subject=p_subject);
        END $f$;

        CREATE FUNCTION platform.begin_installation_credential_write(p_tenant uuid,p_operation uuid,p_token bigint)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_installation uuid; v_work uuid; v_issuer text; v_subject text; v_approval bigint;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR p_tenant IS NULL OR p_operation IS NULL OR p_token IS NULL THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true); PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT x.installation_id,x.work_id,x.actor_issuer,x.actor_subject,x.approval_revision INTO v_installation,v_work,v_issuer,v_subject,v_approval
            FROM platform.installation_credential_intents x WHERE x.tenant_id=p_tenant AND x.operation_id=p_operation;
          IF NOT FOUND OR NOT EXISTS(SELECT FROM platform.get_installation_activation_approval(p_tenant,v_installation,v_issuer,v_subject) a WHERE a.approval_revision=v_approval) THEN RETURN false; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.id=v_work AND w.installation_id=v_installation
            AND w.state='leased' AND w.claim_token=p_token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          UPDATE platform.installation_credential_intents x SET state='writing',updated_at=clock_timestamp()
            WHERE x.tenant_id=p_tenant AND x.operation_id=p_operation AND x.state='prepared';
          RETURN FOUND;
        END $f$;

        CREATE FUNCTION platform.finish_installation_credential_write(p_tenant uuid,p_operation uuid,p_token bigint,p_version bigint)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_installation uuid; v_work uuid; v_issuer text; v_subject text; v_approval bigint;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR p_tenant IS NULL OR p_operation IS NULL OR p_token IS NULL OR p_version IS DISTINCT FROM 1 THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true); PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT x.installation_id,x.work_id,x.actor_issuer,x.actor_subject,x.approval_revision INTO v_installation,v_work,v_issuer,v_subject,v_approval
            FROM platform.installation_credential_intents x WHERE x.tenant_id=p_tenant AND x.operation_id=p_operation;
          IF NOT FOUND OR NOT EXISTS(SELECT FROM platform.get_installation_activation_approval(p_tenant,v_installation,v_issuer,v_subject) a WHERE a.approval_revision=v_approval) THEN RETURN false; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.id=v_work AND w.installation_id=v_installation
            AND w.state='leased' AND w.claim_token=p_token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          UPDATE platform.installation_credential_intents x SET state='stored',vault_version=p_version,updated_at=clock_timestamp()
            WHERE x.tenant_id=p_tenant AND x.operation_id=p_operation AND x.state='writing';
          RETURN FOUND;
        END $f$;
        REVOKE ALL ON FUNCTION platform.create_installation_credential_intent(uuid,uuid,uuid,bigint,text,text,uuid,uuid,text,uuid),
          platform.begin_installation_credential_write(uuid,uuid,bigint),platform.finish_installation_credential_write(uuid,uuid,bigint,bigint) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installation_credential_intents IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_credential_intents) THEN RAISE EXCEPTION 'credential intents exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.finish_installation_credential_write(uuid,uuid,bigint,bigint);
        DROP FUNCTION platform.begin_installation_credential_write(uuid,uuid,bigint);
        DROP FUNCTION platform.create_installation_credential_intent(uuid,uuid,uuid,bigint,text,text,uuid,uuid,text,uuid);
        DROP TABLE platform.installation_credential_intents;
        """);
}
