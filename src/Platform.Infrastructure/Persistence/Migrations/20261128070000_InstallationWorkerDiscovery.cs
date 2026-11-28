using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128070000_InstallationWorkerDiscovery")]
public sealed class InstallationWorkerDiscovery : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.list_installation_work_tenants(p_after uuid,p_limit integer)
        RETURNS TABLE(tenant_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF p_limit IS NULL OR p_limit < 1 OR p_limit > 100 THEN RAISE EXCEPTION 'invalid installation tenant batch'; END IF;
          RETURN QUERY SELECT t.id FROM platform.tenants t
            WHERE p_after IS NULL OR t.id>p_after ORDER BY t.id LIMIT p_limit;
        END $f$;
        REVOKE ALL ON FUNCTION platform.list_installation_work_tenants(uuid,integer) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP FUNCTION platform.list_installation_work_tenants(uuid,integer);");
}
