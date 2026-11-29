using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Commits a local deny fence and remediation intent only. It does not revoke
// the issuer or receiver, and must not produce a successful API response.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128690000_InstallationDisableIntent")]
public sealed class InstallationDisableIntent : Migration
{
    private const string Actions="'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','installation.accepted','installation.egress_consent','installation.approved','installation.uninstalled','installation.vault_retirement_requested','installation.vault_retired','installation.credential_delivered'";
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}},'installation.disable_requested'));
        CREATE TABLE platform.installation_disable_intents (
          tenant_id uuid NOT NULL,operation_id uuid NOT NULL,installation_id uuid NOT NULL,approval_revision bigint NOT NULL,generation_id uuid NOT NULL,
          requested_revision bigint NOT NULL,actor_issuer text NOT NULL,actor_subject text NOT NULL,correlation_id uuid NOT NULL,
          state text NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','revoking','completed')),
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(),updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY(tenant_id,operation_id),UNIQUE(tenant_id,installation_id,requested_revision),
          FOREIGN KEY(tenant_id,installation_id,approval_revision,generation_id) REFERENCES platform.installation_credential_intents(tenant_id,installation_id,approval_revision,generation_id) ON DELETE RESTRICT
        );
        ALTER TABLE platform.installation_disable_intents ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_disable_intents FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_disable_intents_tenant ON platform.installation_disable_intents
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_disable_intents FROM PUBLIC;
        CREATE FUNCTION platform.fence_installation_disable_pending() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF NEW.phase IN ('activating','active','degraded') THEN
            PERFORM set_config('crm.tenant_id',NEW.tenant_id::text,true);
            IF EXISTS(SELECT FROM platform.installation_disable_intents d WHERE d.tenant_id=NEW.tenant_id AND d.installation_id=NEW.id AND d.state IN ('pending','revoking')) THEN
              RAISE EXCEPTION 'credential revocation pending' USING ERRCODE='23514';
            END IF;
          END IF;
          RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION platform.fence_installation_disable_pending() FROM PUBLIC;
        CREATE TRIGGER fence_installation_disable_pending BEFORE INSERT OR UPDATE OF phase,active_generation_id ON platform.installations
          FOR EACH ROW EXECUTE FUNCTION platform.fence_installation_disable_pending();
        ALTER TABLE platform.installations ENABLE ALWAYS TRIGGER fence_installation_disable_pending;
        CREATE FUNCTION platform.begin_installation_disable(t uuid,installation uuid,iss text,sub text,requested bigint,correlation uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_phase text; v_revision bigint; v_approval bigint; v_generation uuid; v_state text; v_actor_issuer text; v_actor_subject text;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR t IS NULL OR installation IS NULL OR iss IS NULL OR sub IS NULL OR requested IS NULL OR requested<1 OR correlation IS NULL
            OR correlation='00000000-0000-0000-0000-000000000000'::uuid THEN RETURN 'not_found'; END IF;
          PERFORM set_config('synchronous_commit','on',true); PERFORM set_config('crm.tenant_id',t::text,true);
          IF NOT platform.lock_active_membership(iss,sub,t) OR NOT platform.lock_verified_staff(iss,sub)
            OR NOT EXISTS(SELECT FROM platform.memberships m WHERE m.tenant_id=t AND m.issuer=iss AND m.subject=sub AND m.status='active' AND m.role IN ('owner','admin')) THEN RETURN 'not_found'; END IF;
          SELECT i.phase,i.revision,i.active_approval_revision,i.active_generation_id INTO v_phase,v_revision,v_approval,v_generation
            FROM platform.installations i WHERE i.tenant_id=t AND i.id=installation FOR UPDATE;
          IF NOT FOUND THEN RETURN 'not_found'; END IF;
          SELECT d.state,d.actor_issuer,d.actor_subject INTO v_state,v_actor_issuer,v_actor_subject FROM platform.installation_disable_intents d
            WHERE d.tenant_id=t AND d.installation_id=installation AND d.requested_revision=requested;
          IF FOUND THEN
            IF v_phase='disabled' AND v_actor_issuer=iss AND v_actor_subject=sub THEN RETURN v_state; END IF;
            RETURN 'stale';
          END IF;
          IF v_revision<>requested THEN RETURN 'stale'; END IF;
          IF v_phase NOT IN ('active','degraded') OR v_approval IS NULL OR v_generation IS NULL THEN RETURN 'conflict'; END IF;
          INSERT INTO platform.installation_disable_intents(tenant_id,operation_id,installation_id,approval_revision,generation_id,requested_revision,actor_issuer,actor_subject,correlation_id)
            VALUES(t,gen_random_uuid(),installation,v_approval,v_generation,requested,iss,sub,correlation);
          UPDATE platform.installations i SET phase='disabled',revision=i.revision+1 WHERE i.tenant_id=t AND i.id=installation;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,iss,sub,'installation.disable_requested',installation,'Disable requested; credential revocation pending',correlation::text);
          RETURN 'pending';
        END $f$;
        REVOKE ALL ON FUNCTION platform.begin_installation_disable(uuid,uuid,text,text,bigint,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'disable intent downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_disable_intents,audit.entries IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_disable_intents) OR EXISTS(SELECT FROM audit.entries WHERE action='installation.disable_requested') THEN RAISE EXCEPTION 'disable intent exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.begin_installation_disable(uuid,uuid,text,text,bigint,uuid);
        DROP TRIGGER fence_installation_disable_pending ON platform.installations;
        DROP FUNCTION platform.fence_installation_disable_pending();
        DROP TABLE platform.installation_disable_intents;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}}));
        """);
}
