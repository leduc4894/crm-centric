using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128680000_InstallationGrantedScopeSummary")]
public sealed class InstallationGrantedScopeSummary : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.get_installation_granted_scopes(p_tenant uuid,p_installation uuid)
        RETURNS TABLE(granted_scopes text[]) LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS $f$
          SELECT a.granted_scopes FROM platform.installations i JOIN platform.installation_approvals a
            ON a.tenant_id=i.tenant_id AND a.installation_id=i.id AND a.approval_revision=i.active_approval_revision
          WHERE p_tenant=NULLIF(current_setting('crm.tenant_id',true),'')::uuid AND i.tenant_id=p_tenant AND i.id=p_installation
            AND i.phase IN ('active','degraded')
        $f$;
        REVOKE ALL ON FUNCTION platform.get_installation_granted_scopes(uuid,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'scope summary downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations WHERE phase IN ('active','degraded')) THEN RAISE EXCEPTION 'active installation exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.get_installation_granted_scopes(uuid,uuid);
        """);
}
