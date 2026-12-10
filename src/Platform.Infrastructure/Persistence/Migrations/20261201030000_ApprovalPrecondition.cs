using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201030000_ApprovalPrecondition")]
public sealed class ApprovalPrecondition : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE FUNCTION platform.installation_approval_status(t uuid,i uuid,iss text,sub text)
        RETURNS TABLE(revision bigint,eligible boolean)
        LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT x.revision,x.state='pending_approval' AND x.approved_hash IS NULL FROM integration.installations x
                WHERE x.tenant_id=t AND x.id=i AND platform.binding_manager(t,iss,sub)
        $f$;
        REVOKE ALL ON FUNCTION platform.installation_approval_status(uuid,uuid,text,text) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) =>
        migrations.Sql("DROP FUNCTION platform.installation_approval_status(uuid,uuid,text,text)");
}
