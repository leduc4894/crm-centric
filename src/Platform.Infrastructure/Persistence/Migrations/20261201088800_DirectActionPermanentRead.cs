using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Platform.Infrastructure.Persistence.Migrations;
[DbContext(typeof(PlatformDbContext))]
[Migration("20261201088800_DirectActionPermanentRead")]
public sealed class DirectActionPermanentRead : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE FUNCTION platform.read_direct_action_attempt_context(t uuid,action uuid,lease uuid)
        RETURNS TABLE(permanent_dedup_v1 boolean,prior_potentially_sent boolean)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          RETURN QUERY SELECT a.permanent_dedup_v1,EXISTS(SELECT FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action))
            FROM integration.direct_action_outbox a WHERE (a.tenant_id,a.id,a.state,a.lease_token)=(t,action,'leased',lease)
            AND a.lease_until>clock_timestamp();
        END $f$;
        REVOKE ALL ON FUNCTION platform.read_direct_action_attempt_context(uuid,uuid,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DO $f$ BEGIN RAISE EXCEPTION 'DIRECT_ACTION_PERMANENT_READ_ROLLBACK_UNSAFE'; END $f$;
        """);
}
