using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128500000_InstallationPendingUninstall")]
public sealed class InstallationPendingUninstall : Migration
{
    private const string Actions="'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','installation.accepted','installation.egress_consent','installation.approved'";
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}},'installation.uninstalled'));
        CREATE FUNCTION platform.uninstall_pending_installation(t uuid, installation uuid, iss text, sub text, expected bigint, correlation uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_phase text; v_revision bigint;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' OR current_setting('fsync') <> 'on' OR current_setting('full_page_writes') <> 'on'
            OR t IS DISTINCT FROM NULLIF(current_setting('crm.tenant_id',true),'')::uuid OR correlation IS NULL OR expected IS NULL THEN RETURN 'unavailable'; END IF;
          IF NOT platform.lock_active_membership(iss,sub,t) OR NOT platform.lock_verified_staff(iss,sub)
            OR NOT EXISTS(SELECT FROM platform.memberships m WHERE m.tenant_id=t AND m.issuer=iss AND m.subject=sub AND m.status='active' AND m.role IN ('owner','admin')) THEN
            RETURN 'forbidden';
          END IF;
          PERFORM set_config('synchronous_commit','on',true);
          SELECT i.phase,i.revision INTO v_phase,v_revision FROM platform.installations i WHERE i.tenant_id=t AND i.id=installation FOR UPDATE;
          IF NOT FOUND THEN RETURN 'not_found'; END IF;
          IF v_revision<>expected THEN RETURN 'stale'; END IF;
          IF v_phase NOT IN ('pending_manifest','awaiting_egress_consent','fetching_schemas','pending_approval','failed') OR
            EXISTS(SELECT FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.installation_id=installation) THEN RETURN 'remediation'; END IF;
          UPDATE platform.installations SET phase='uninstalled',revision=revision+1 WHERE tenant_id=t AND id=installation;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,iss,sub,'installation.uninstalled',installation,'Pending installation uninstalled',correlation::text);
          RETURN 'uninstalled';
        END $f$;
        REVOKE ALL ON FUNCTION platform.uninstall_pending_installation(uuid,uuid,text,text,bigint,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        LOCK TABLE audit.entries IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'uninstall downgrade requires read committed'; END IF;
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM audit.entries WHERE action='installation.uninstalled') THEN RAISE EXCEPTION 'uninstall audit exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.uninstall_pending_installation(uuid,uuid,text,text,bigint,uuid);
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}}));
        """);
}
