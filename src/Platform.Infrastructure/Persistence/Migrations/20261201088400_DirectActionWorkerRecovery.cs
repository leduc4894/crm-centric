using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201088400_DirectActionWorkerRecovery")]
public sealed class DirectActionWorkerRecovery : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE FUNCTION platform.recover_direct_action_batch(t uuid,batch_size integer) RETURNS integer
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE item uuid; recovered integer := 0;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          IF batch_size IS NULL OR batch_size<1 OR batch_size>100 THEN RAISE invalid_parameter_value; END IF;
          FOR item IN SELECT a.id FROM integration.direct_action_outbox a
              WHERE a.tenant_id=t AND a.state='sending' AND a.lease_until<=clock_timestamp()
              ORDER BY a.lease_until,a.id FOR UPDATE OF a SKIP LOCKED LIMIT batch_size LOOP
            IF platform.recover_direct_action(t,item)='outcome_unknown' THEN recovered:=recovered+1; END IF;
          END LOOP;
          RETURN recovered;
        END $f$;
        REVOKE ALL ON FUNCTION platform.recover_direct_action_batch(uuid,integer) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DO $f$ BEGIN RAISE EXCEPTION 'DIRECT_ACTION_WORKER_RECOVERY_ROLLBACK_UNSAFE'; END $f$;
        """);
}
