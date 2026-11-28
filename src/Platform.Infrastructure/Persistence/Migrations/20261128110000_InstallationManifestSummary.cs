using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128110000_InstallationManifestSummary")]
public sealed class InstallationManifestSummary : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.get_installation_manifest_summary(p_tenant uuid,p_installation uuid)
        RETURNS TABLE(module_id text,version text,manifest_hash text,requested_scopes text[],requested_origins text[],schema_origins text[])
        LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS $f$
          SELECT s.module_id,s.version,s.manifest_hash,s.requested_scopes,s.requested_origins,s.schema_origins
          FROM platform.installation_manifest_snapshots s
          WHERE p_tenant=NULLIF(current_setting('crm.tenant_id',true),'')::uuid
            AND s.tenant_id=p_tenant AND s.installation_id=p_installation AND s.sidecar_bytes IS NOT NULL
        $f$;
        REVOKE ALL ON FUNCTION platform.get_installation_manifest_summary(uuid,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP FUNCTION platform.get_installation_manifest_summary(uuid,uuid);");
}
