using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201089400_DirectActionScopeEnforce")]
public sealed class DirectActionScopeEnforce : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        ALTER TABLE integration.direct_action_worker_authority ALTER COLUMN require_privilege_validation SET DEFAULT true;
        DO $f$
        DECLARE tenant uuid;
        BEGIN
          FOR tenant IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',tenant::text,true);
            UPDATE integration.direct_action_worker_authority SET require_privilege_validation=true WHERE tenant_id=tenant;
          END LOOP;
        END $f$;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("DO $f$ BEGIN RAISE EXCEPTION 'DIRECT_ACTION_SCOPE_ENFORCE_ROLLBACK_UNSAFE'; END $f$;");
}
