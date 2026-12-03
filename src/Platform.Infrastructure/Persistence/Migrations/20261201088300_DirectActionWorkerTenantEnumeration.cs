using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201088300_DirectActionWorkerTenantEnumeration")]
public sealed class DirectActionWorkerTenantEnumeration : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE POLICY worker_own_authority ON integration.direct_action_worker_authority
          FOR SELECT USING (login_name = session_user AND EXISTS (
            SELECT FROM pg_catalog.pg_roles r WHERE r.oid=login_oid AND r.rolname=session_user
              AND r.rolcanlogin AND NOT(r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication)));
        CREATE FUNCTION platform.list_direct_action_worker_tenants(after_id uuid,page_size integer)
          RETURNS TABLE(id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF page_size IS NULL OR page_size<1 OR page_size>100 THEN RAISE invalid_parameter_value; END IF;
          RETURN QUERY SELECT a.tenant_id FROM integration.direct_action_worker_authority a
            JOIN pg_catalog.pg_roles r ON (r.oid,r.rolname)=(a.login_oid,a.login_name)
            WHERE r.rolname=session_user AND r.rolcanlogin AND NOT(r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication)
              AND a.active AND (after_id IS NULL OR a.tenant_id>after_id)
            ORDER BY a.tenant_id LIMIT page_size;
        END $f$;
        REVOKE ALL ON FUNCTION platform.list_direct_action_worker_tenants(uuid,integer) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DO $f$ BEGIN RAISE EXCEPTION 'DIRECT_ACTION_WORKER_TENANT_ROLLBACK_UNSAFE'; END $f$;
        """);
}
