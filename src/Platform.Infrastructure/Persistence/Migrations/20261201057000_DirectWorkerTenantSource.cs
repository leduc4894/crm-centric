using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201057000_DirectWorkerTenantSource")]
public sealed class DirectWorkerTenantSource : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE FUNCTION platform.list_direct_worker_tenants(after_id uuid,page_size integer)
        RETURNS TABLE(id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF page_size IS NULL OR page_size<1 OR page_size>100 THEN RAISE invalid_parameter_value; END IF;
          RETURN QUERY SELECT t.id FROM platform.tenants t WHERE after_id IS NULL OR t.id>after_id ORDER BY t.id LIMIT page_size;
        END $f$;
        REVOKE ALL ON FUNCTION platform.list_direct_worker_tenants(uuid,integer) FROM PUBLIC;
        DO $acl$ BEGIN
          IF EXISTS (SELECT FROM pg_catalog.pg_proc p CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
              WHERE p.oid='platform.list_direct_worker_tenants(uuid,integer)'::regprocedure AND a.grantee<>p.proowner) THEN
            RAISE EXCEPTION 'DIRECT_CREDENTIAL_ACL_INVALID' USING ERRCODE='42501';
          END IF;
        END $acl$;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("DROP FUNCTION platform.list_direct_worker_tenants(uuid,integer);");
}
