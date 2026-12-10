using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Platform.Infrastructure.Persistence.Migrations;
[DbContext(typeof(PlatformDbContext))]
[Migration("20261201089200_DirectActionPermanentEnable")]
public sealed class DirectActionPermanentEnable : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        DROP TRIGGER fence_permanent_dedup_until_ready ON integration.direct_action_outbox;
        DROP FUNCTION integration.fence_permanent_dedup_until_ready();
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DO $f$ BEGIN RAISE EXCEPTION 'DIRECT_ACTION_PERMANENT_ENABLE_ROLLBACK_UNSAFE'; END $f$;
        """);
}
