using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// A trusted operator attestation, not proof of receiver policy enforcement.
// Ungranted: the operator must authenticate the recipient and transfer the
// exact Vault version securely before the managed caller records confirmation.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128540000_InstallationCredentialDelivery")]
public sealed class InstallationCredentialDelivery : Migration
{
    private const string Actions="'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','installation.accepted','installation.egress_consent','installation.approved','installation.uninstalled','installation.vault_retirement_requested','installation.vault_retired'";
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}},'installation.credential_delivered'));
        CREATE TABLE platform.installation_credential_deliveries (
          tenant_id uuid NOT NULL,operation_id uuid NOT NULL,installation_id uuid NOT NULL,work_id uuid NOT NULL,
          approval_revision bigint NOT NULL,generation_id uuid NOT NULL,receiver_origin text NOT NULL,
          actor_issuer text NOT NULL,actor_subject text NOT NULL,vault_version bigint NOT NULL CHECK(vault_version=1),
          correlation_id uuid NOT NULL,confirmed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY(tenant_id,operation_id),FOREIGN KEY(tenant_id,operation_id) REFERENCES platform.installation_credential_intents(tenant_id,operation_id) ON DELETE RESTRICT,
          FOREIGN KEY(tenant_id,installation_id) REFERENCES platform.installations(tenant_id,id) ON DELETE RESTRICT,
          FOREIGN KEY(tenant_id,work_id) REFERENCES platform.installation_work(tenant_id,id) ON DELETE RESTRICT
        );
        ALTER TABLE platform.installation_credential_deliveries ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_credential_deliveries FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_credential_deliveries_tenant ON platform.installation_credential_deliveries
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_credential_deliveries FROM PUBLIC;
        CREATE FUNCTION platform.confirm_installation_credential_delivery(t uuid,installation uuid,work uuid,token bigint,iss text,sub text,operation uuid,generation uuid,version bigint,origin text,correlation uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_approval bigint; v_origins text[];
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR t IS NULL OR installation IS NULL OR work IS NULL OR token IS NULL OR iss IS NULL OR sub IS NULL OR operation IS NULL OR generation IS NULL
            OR version IS DISTINCT FROM 1 OR origin IS NULL OR correlation IS NULL OR correlation='00000000-0000-0000-0000-000000000000'::uuid THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          SELECT a.approval_revision INTO v_approval FROM platform.get_installation_activation_approval(t,installation,iss,sub) a;
          IF NOT FOUND THEN RETURN false; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=t AND w.id=work AND w.installation_id=installation
            AND w.state='leased' AND w.claim_token=token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          PERFORM c.operation_id FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.operation_id=operation AND c.installation_id=installation
            AND c.work_id=work AND c.approval_revision=v_approval AND c.generation_id=generation AND c.actor_issuer=iss AND c.actor_subject=sub AND c.state='stored' AND c.vault_version=version FOR SHARE;
          IF NOT FOUND THEN RETURN false; END IF;
          SELECT h.allowed_origins INTO v_origins FROM platform.installation_egress_policy_head h WHERE h.singleton AND h.allowed_origins IS NOT NULL FOR SHARE;
          IF NOT FOUND OR NOT(origin=ANY(v_origins)) THEN RETURN false; END IF;
          INSERT INTO platform.installation_credential_deliveries(tenant_id,operation_id,installation_id,work_id,approval_revision,generation_id,receiver_origin,actor_issuer,actor_subject,vault_version,correlation_id)
            VALUES(t,operation,installation,work,v_approval,generation,origin,iss,sub,version,correlation) ON CONFLICT(tenant_id,operation_id) DO NOTHING;
          IF FOUND THEN
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
              VALUES(gen_random_uuid(),t,iss,sub,'installation.credential_delivered',installation,'Challenge credential delivery confirmed',correlation::text);
          END IF;
          RETURN EXISTS(SELECT FROM platform.installation_credential_deliveries d WHERE d.tenant_id=t AND d.operation_id=operation AND d.installation_id=installation
            AND d.work_id=work AND d.approval_revision=v_approval AND d.generation_id=generation AND d.receiver_origin=origin AND d.actor_issuer=iss AND d.actor_subject=sub AND d.vault_version=version);
        END $f$;
        REVOKE ALL ON FUNCTION platform.confirm_installation_credential_delivery(uuid,uuid,uuid,bigint,text,text,uuid,uuid,bigint,text,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'delivery downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_credential_deliveries,audit.entries IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_credential_deliveries) OR EXISTS(SELECT FROM audit.entries WHERE action='installation.credential_delivered') THEN
              RAISE EXCEPTION 'credential delivery data exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.confirm_installation_credential_delivery(uuid,uuid,uuid,bigint,text,text,uuid,uuid,bigint,text,uuid);
        DROP TABLE platform.installation_credential_deliveries;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}}));
        """);
}
