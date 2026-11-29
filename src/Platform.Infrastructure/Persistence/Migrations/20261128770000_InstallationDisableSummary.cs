using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128770000_InstallationDisableSummary")]
public sealed class InstallationDisableSummary : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.installation_disable_pending(t uuid,installation uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF t IS NULL OR installation IS NULL OR t IS DISTINCT FROM NULLIF(current_setting('crm.tenant_id',true),'')::uuid THEN RETURN true; END IF;
          RETURN EXISTS(SELECT FROM platform.installation_disable_intents d WHERE d.tenant_id=t AND d.installation_id=installation AND d.state IN ('pending','revoking'));
        END $f$;
        REVOKE ALL ON FUNCTION platform.installation_disable_pending(uuid,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP FUNCTION platform.installation_disable_pending(uuid,uuid);");
}
