using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128830000_InstallationMultipleIssuerBindings")]
public sealed class InstallationMultipleIssuerBindings : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installation_issuer_bindings ADD COLUMN primary_binding boolean NOT NULL DEFAULT true;
        ALTER TABLE platform.installation_issuer_bindings DROP CONSTRAINT installation_issuer_bindings_pkey;
        ALTER TABLE platform.installation_issuer_bindings ADD PRIMARY KEY(tenant_id,installation_id,generation_id,client_uuid);
        CREATE UNIQUE INDEX installation_issuer_primary ON platform.installation_issuer_bindings(tenant_id,installation_id,generation_id) WHERE primary_binding;
        CREATE OR REPLACE FUNCTION platform.register_installation_issuer_binding(t uuid,installation uuid,generation uuid,receiver uuid,p_receiver_revision bigint,
          p_issuer text,p_client text,p_audience text,p_admin_origin text,p_realm text,p_client_uuid uuid,correlation uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_approval bigint; v_phase text; v_active_generation uuid; v_revision bigint;
        BEGIN
          IF session_user<>current_user OR session_user<>(SELECT pg_get_userbyid(nspowner) FROM pg_namespace WHERE nspname='platform') THEN RAISE insufficient_privilege; END IF;
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR t IS NULL OR installation IS NULL OR generation IS NULL OR receiver IS NULL OR p_receiver_revision IS NULL OR p_receiver_revision<1
            OR p_issuer IS NULL OR p_client IS NULL OR p_audience IS NULL OR p_admin_origin IS NULL OR p_realm IS NULL OR p_client_uuid IS NULL
            OR p_client_uuid='00000000-0000-0000-0000-000000000000'::uuid OR correlation IS NULL OR correlation='00000000-0000-0000-0000-000000000000'::uuid THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true); PERFORM set_config('crm.tenant_id',t::text,true);
          SELECT i.phase,i.active_approval_revision,i.active_generation_id INTO v_phase,v_approval,v_active_generation FROM platform.installations i
            WHERE i.tenant_id=t AND i.id=installation FOR UPDATE;
          IF NOT FOUND OR v_phase NOT IN ('activating','active','degraded') OR v_approval IS NULL OR (v_phase IN ('active','degraded') AND v_active_generation IS DISTINCT FROM generation) THEN RETURN false; END IF;
          PERFORM c.operation_id FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.installation_id=installation AND c.approval_revision=v_approval
            AND c.generation_id=generation AND c.state='stored' AND c.vault_version=1 FOR SHARE;
          IF NOT FOUND THEN RETURN false; END IF;
          SELECT h.revision INTO v_revision FROM platform.integration_receiver_trust_head h WHERE h.singleton AND h.snapshot IS NOT NULL FOR SHARE;
          IF NOT FOUND OR v_revision<>p_receiver_revision THEN RETURN false; END IF;
          IF EXISTS(SELECT FROM platform.installation_issuer_bindings b WHERE b.tenant_id=t AND b.installation_id=installation AND b.generation_id=generation)
             AND NOT EXISTS(SELECT FROM platform.installation_issuer_bindings b WHERE b.tenant_id=t AND b.installation_id=installation AND b.generation_id=generation AND b.client_uuid=p_client_uuid)
             AND NOT EXISTS(SELECT FROM platform.installation_issuer_provision_intents x WHERE x.tenant_id=t AND x.installation_id=installation AND x.generation_id=generation
                 AND x.approval_revision=v_approval AND x.operation_id=p_client_uuid AND x.audience=p_audience AND x.admin_origin=p_admin_origin AND x.realm=p_realm
                 AND p_issuer=p_admin_origin||'/realms/'||p_realm AND p_client='crm-install-'||replace(installation::text,'-','')||'-'||replace(generation::text,'-','')||'-'||encode(sha256(convert_to(p_audience,'UTF8')),'hex')
                 AND x.state='client_disabled' AND x.retirement_state='pending') THEN RETURN false; END IF;
          INSERT INTO platform.installation_issuer_bindings(tenant_id,installation_id,approval_revision,generation_id,receiver_id,receiver_revision,issuer,client_id,audience,admin_origin,realm,client_uuid,correlation_id,primary_binding)
            VALUES(t,installation,v_approval,generation,receiver,p_receiver_revision,p_issuer,p_client,p_audience,p_admin_origin,p_realm,p_client_uuid,correlation,NOT EXISTS(SELECT FROM platform.installation_issuer_bindings b WHERE b.tenant_id=t AND b.installation_id=installation AND b.generation_id=generation)) ON CONFLICT DO NOTHING;
          IF FOUND THEN
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
              VALUES(gen_random_uuid(),t,'system:operator',session_user,'installation.issuer_bound',installation,'Issuer client identity bound',correlation::text);
          END IF;
          RETURN EXISTS(SELECT FROM platform.installation_issuer_bindings b WHERE b.tenant_id=t AND b.installation_id=installation AND b.approval_revision=v_approval
            AND b.generation_id=generation AND b.receiver_id=receiver AND b.issuer=p_issuer AND b.client_id=p_client
            AND b.audience=p_audience AND b.admin_origin=p_admin_origin AND b.realm=p_realm AND b.client_uuid=p_client_uuid);
        END $f$;
        CREATE OR REPLACE FUNCTION platform.claim_installation_disable(p_tenant uuid,p_installation uuid,p_revision bigint)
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
              AND b.primary_binding AND b.tenant_id=d.tenant_id AND b.installation_id=d.installation_id AND b.approval_revision=d.approval_revision AND b.generation_id=d.generation_id
              AND c.tenant_id=d.tenant_id AND c.installation_id=d.installation_id AND c.approval_revision=d.approval_revision AND c.generation_id=d.generation_id
              AND c.state IN ('stored','vault_retiring','vault_retired') AND c.vault_version=1
            RETURNING d.operation_id,d.claim_token,c.operation_id,c.generation_id,c.binding_fingerprint,b.issuer,b.client_id,b.audience,b.admin_origin,b.realm,b.client_uuid,d.correlation_id;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.lock_installation_disable_lease(p_tenant uuid,p_operation uuid,p_token bigint)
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
            JOIN platform.installation_issuer_bindings b ON b.primary_binding AND b.tenant_id=d.tenant_id AND b.installation_id=d.installation_id AND b.generation_id=d.generation_id AND b.approval_revision=d.approval_revision
            JOIN platform.installation_credential_intents c ON c.tenant_id=d.tenant_id AND c.installation_id=d.installation_id AND c.generation_id=d.generation_id AND c.approval_revision=d.approval_revision
            WHERE d.tenant_id=p_tenant AND d.operation_id=p_operation AND d.state='revoking' AND d.claim_token=p_token AND d.lease_until>clock_timestamp()
              AND i.revision>1 AND i.revision-1=d.requested_revision AND i.active_approval_revision=d.approval_revision AND i.active_generation_id=d.generation_id FOR UPDATE OF d;
        END $f$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installation_issuer_bindings IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_issuer_bindings WHERE NOT primary_binding) THEN RAISE EXCEPTION 'multiple issuer bindings exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        CREATE OR REPLACE FUNCTION platform.register_installation_issuer_binding(t uuid,installation uuid,generation uuid,receiver uuid,p_receiver_revision bigint,
          p_issuer text,p_client text,p_audience text,p_admin_origin text,p_realm text,p_client_uuid uuid,correlation uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_approval bigint; v_phase text; v_active_generation uuid; v_revision bigint;
        BEGIN
          IF session_user<>current_user OR session_user<>(SELECT pg_get_userbyid(nspowner) FROM pg_namespace WHERE nspname='platform') THEN RAISE insufficient_privilege; END IF;
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR t IS NULL OR installation IS NULL OR generation IS NULL OR receiver IS NULL OR p_receiver_revision IS NULL OR p_receiver_revision<1
            OR p_issuer IS NULL OR p_client IS NULL OR p_audience IS NULL OR p_admin_origin IS NULL OR p_realm IS NULL OR p_client_uuid IS NULL
            OR p_client_uuid='00000000-0000-0000-0000-000000000000'::uuid OR correlation IS NULL OR correlation='00000000-0000-0000-0000-000000000000'::uuid THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true); PERFORM set_config('crm.tenant_id',t::text,true);
          SELECT i.phase,i.active_approval_revision,i.active_generation_id INTO v_phase,v_approval,v_active_generation FROM platform.installations i
            WHERE i.tenant_id=t AND i.id=installation FOR UPDATE;
          IF NOT FOUND OR v_phase NOT IN ('activating','active','degraded') OR v_approval IS NULL OR (v_phase IN ('active','degraded') AND v_active_generation IS DISTINCT FROM generation) THEN RETURN false; END IF;
          PERFORM c.operation_id FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.installation_id=installation AND c.approval_revision=v_approval
            AND c.generation_id=generation AND c.state='stored' AND c.vault_version=1 FOR SHARE;
          IF NOT FOUND THEN RETURN false; END IF;
          SELECT h.revision INTO v_revision FROM platform.integration_receiver_trust_head h WHERE h.singleton AND h.snapshot IS NOT NULL FOR SHARE;
          IF NOT FOUND OR v_revision<>p_receiver_revision THEN RETURN false; END IF;
          INSERT INTO platform.installation_issuer_bindings(tenant_id,installation_id,approval_revision,generation_id,receiver_id,receiver_revision,issuer,client_id,audience,admin_origin,realm,client_uuid,correlation_id)
            VALUES(t,installation,v_approval,generation,receiver,p_receiver_revision,p_issuer,p_client,p_audience,p_admin_origin,p_realm,p_client_uuid,correlation) ON CONFLICT DO NOTHING;
          IF FOUND THEN
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
              VALUES(gen_random_uuid(),t,'system:operator',session_user,'installation.issuer_bound',installation,'Issuer client identity bound',correlation::text);
          END IF;
          RETURN EXISTS(SELECT FROM platform.installation_issuer_bindings b WHERE b.tenant_id=t AND b.installation_id=installation AND b.approval_revision=v_approval
            AND b.generation_id=generation AND b.receiver_id=receiver AND b.issuer=p_issuer AND b.client_id=p_client
            AND b.audience=p_audience AND b.admin_origin=p_admin_origin AND b.realm=p_realm AND b.client_uuid=p_client_uuid);
        END $f$;
        CREATE OR REPLACE FUNCTION platform.claim_installation_disable(p_tenant uuid,p_installation uuid,p_revision bigint)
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
        CREATE OR REPLACE FUNCTION platform.lock_installation_disable_lease(p_tenant uuid,p_operation uuid,p_token bigint)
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
        DROP INDEX platform.installation_issuer_primary;
        ALTER TABLE platform.installation_issuer_bindings DROP CONSTRAINT installation_issuer_bindings_pkey;
        ALTER TABLE platform.installation_issuer_bindings ADD PRIMARY KEY(tenant_id,installation_id,generation_id);
        ALTER TABLE platform.installation_issuer_bindings DROP COLUMN primary_binding;
        """);
}
