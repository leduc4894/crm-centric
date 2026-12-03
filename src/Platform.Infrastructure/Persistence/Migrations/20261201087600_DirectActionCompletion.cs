using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201087600_DirectActionCompletion")]
public sealed class DirectActionCompletion : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        ALTER TABLE integration.direct_action_attempt ADD COLUMN result text CHECK(result IN ('succeeded','terminal_failed','outcome_unknown')),
          ADD COLUMN correlation_id uuid, ADD COLUMN finished_at timestamptz;
        CREATE FUNCTION platform.complete_direct_action(t uuid, action uuid, lease uuid, permit uuid, result text, correlation uuid) RETURNS text
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE a integration.direct_action_outbox%ROWTYPE; n integer;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          IF action IS NULL OR lease IS NULL OR permit IS NULL OR result IS NULL OR result NOT IN ('succeeded','terminal_failed','outcome_unknown') OR correlation IS NULL
            THEN RAISE EXCEPTION 'DIRECT_ACTION_RESULT_INVALID' USING ERRCODE='22023'; END IF;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          IF NOT FOUND OR a.state<>'sending' OR a.lease_token IS DISTINCT FROM lease OR a.lease_until<=clock_timestamp() THEN RETURN 'stale'; END IF;
          UPDATE integration.direct_action_attempt p SET result=complete_direct_action.result,correlation_id=correlation,finished_at=clock_timestamp()
            WHERE (p.tenant_id,p.action_id,p.permit_id)=(t,action,permit) AND p.result IS NULL;
          GET DIAGNOSTICS n=ROW_COUNT;
          IF n<>1 THEN RETURN 'stale'; END IF;
          UPDATE integration.direct_action_outbox x SET state=complete_direct_action.result,lease_token=NULL,lease_until=NULL,lease_worker=NULL
            WHERE (x.tenant_id,x.id)=(t,action);
          RETURN result;
        END $f$;
        REVOKE ALL ON FUNCTION platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox,integration.direct_action_attempt IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_attempt NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS(SELECT FROM integration.direct_action_outbox) OR EXISTS(SELECT FROM integration.direct_action_attempt) OR EXISTS (
            SELECT FROM pg_proc p CROSS JOIN LATERAL aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a
            WHERE p.oid='platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid)'::regprocedure AND a.grantee<>p.proowner
          ) THEN RAISE EXCEPTION 'DIRECT_ACTION_COMPLETION_ROLLBACK_UNSAFE'; END IF;
        END $f$;
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_attempt FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid);
        ALTER TABLE integration.direct_action_attempt DROP COLUMN result, DROP COLUMN correlation_id, DROP COLUMN finished_at;
        """);
}
