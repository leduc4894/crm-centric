using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128410000_InstallationActivationApproval")]
public sealed class InstallationActivationApproval : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.get_installation_activation_approval(p_tenant uuid,p_installation uuid,p_issuer text,p_subject text)
        RETURNS TABLE(approval_revision bigint,manifest_hash text,schema_hashes text[],granted_scopes text[],approved_origins text[])
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM FROM platform.lock_installation_activation_proof(p_tenant,p_installation,p_issuer,p_subject);
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY SELECT a.approval_revision,a.manifest_hash,a.schema_hashes,a.granted_scopes,a.approved_origins
            FROM platform.installations i JOIN platform.installation_approvals a ON a.tenant_id=i.tenant_id AND a.installation_id=i.id AND a.approval_revision=i.active_approval_revision
            WHERE i.tenant_id=p_tenant AND i.id=p_installation AND i.phase='activating' AND a.actor_issuer=p_issuer AND a.actor_subject=p_subject;
        END $f$;
        REVOKE ALL ON FUNCTION platform.get_installation_activation_approval(uuid,uuid,text,text) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'activation approval downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations) THEN RAISE EXCEPTION 'installation data exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.get_installation_activation_approval(uuid,uuid,text,text);
        """);
}
