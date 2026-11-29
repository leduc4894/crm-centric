using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128340000_InstallationSchemaSummary")]
public sealed class InstallationSchemaSummary : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.get_installation_schema_summary(p_tenant uuid,p_installation uuid)
        RETURNS TABLE(schemas jsonb) LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS $f$
          SELECT coalesce((SELECT jsonb_agg(jsonb_build_object('uri',s.uri,'version',s.version,'sha256',s.sha256) ORDER BY s.ordinal)
            FROM platform.installation_schema_snapshots s WHERE s.tenant_id=p_tenant AND s.installation_id=p_installation),'[]'::jsonb)
          FROM platform.installation_manifest_snapshots m JOIN platform.installations i ON i.tenant_id=m.tenant_id AND i.id=m.installation_id
          WHERE p_tenant=NULLIF(current_setting('crm.tenant_id',true),'')::uuid AND m.tenant_id=p_tenant AND m.installation_id=p_installation
            AND m.schemas_verified AND m.sidecar_bytes IS NOT NULL AND i.phase='pending_approval'
        $f$;
        REVOKE ALL ON FUNCTION platform.get_installation_schema_summary(uuid,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP FUNCTION platform.get_installation_schema_summary(uuid,uuid);");
}
