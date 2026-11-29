using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Operator-only immutable identifier binding. It is neither proof that the
// issuer/receiver enforce the profile nor a credential or activation grant.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128710000_InstallationIssuerBindings")]
public sealed class InstallationIssuerBindings : Migration
{
    private const string Actions="'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','installation.accepted','installation.egress_consent','installation.approved','installation.uninstalled','installation.vault_retirement_requested','installation.vault_retired','installation.credential_delivered','installation.disable_requested'";
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}},'installation.issuer_bound'));
        CREATE TABLE platform.installation_issuer_bindings (
          tenant_id uuid NOT NULL,installation_id uuid NOT NULL,approval_revision bigint NOT NULL,generation_id uuid NOT NULL,
          receiver_id uuid NOT NULL,receiver_revision bigint NOT NULL CHECK(receiver_revision>0),issuer text NOT NULL,client_id text NOT NULL,audience text NOT NULL,
          admin_origin text NOT NULL,realm text NOT NULL,client_uuid uuid NOT NULL,correlation_id uuid NOT NULL,bound_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY(tenant_id,installation_id,generation_id),UNIQUE(issuer,client_id),UNIQUE(admin_origin,realm,client_uuid),
          FOREIGN KEY(tenant_id,installation_id,approval_revision,generation_id) REFERENCES platform.installation_credential_intents(tenant_id,installation_id,approval_revision,generation_id) ON DELETE RESTRICT
        );
        ALTER TABLE platform.installation_issuer_bindings ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_issuer_bindings FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_issuer_bindings_tenant ON platform.installation_issuer_bindings
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_issuer_bindings FROM PUBLIC;
        CREATE FUNCTION platform.prevent_installation_issuer_binding_mutation() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN RAISE EXCEPTION 'issuer binding is immutable' USING ERRCODE='23514'; END $f$;
        REVOKE ALL ON FUNCTION platform.prevent_installation_issuer_binding_mutation() FROM PUBLIC;
        CREATE TRIGGER prevent_installation_issuer_binding_mutation BEFORE UPDATE OR DELETE ON platform.installation_issuer_bindings
          FOR EACH ROW EXECUTE FUNCTION platform.prevent_installation_issuer_binding_mutation();
        ALTER TABLE platform.installation_issuer_bindings ENABLE ALWAYS TRIGGER prevent_installation_issuer_binding_mutation;
        CREATE FUNCTION platform.register_installation_issuer_binding(t uuid,installation uuid,generation uuid,receiver uuid,p_receiver_revision bigint,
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
        REVOKE ALL ON FUNCTION platform.register_installation_issuer_binding(uuid,uuid,uuid,uuid,bigint,text,text,text,text,text,uuid,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'issuer binding downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_issuer_bindings,audit.entries IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_issuer_bindings) OR EXISTS(SELECT FROM audit.entries WHERE action='installation.issuer_bound') THEN RAISE EXCEPTION 'issuer binding exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.register_installation_issuer_binding(uuid,uuid,uuid,uuid,bigint,text,text,text,text,text,uuid,uuid);
        DROP TRIGGER prevent_installation_issuer_binding_mutation ON platform.installation_issuer_bindings;
        DROP FUNCTION platform.prevent_installation_issuer_binding_mutation();
        DROP TABLE platform.installation_issuer_bindings;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}}));
        """);
}
