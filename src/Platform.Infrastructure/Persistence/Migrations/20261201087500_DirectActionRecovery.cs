using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201087500_DirectActionRecovery")]
public sealed class DirectActionRecovery : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        -- A committed permit may already have reached the receiver, even if no response was saved.
        -- Recovery never turns an uncertain send into a fresh attempt by itself.
        CREATE FUNCTION platform.recover_direct_action(t uuid, action uuid) RETURNS text
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE a integration.direct_action_outbox%ROWTYPE;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          IF NOT FOUND THEN RETURN 'unavailable'; END IF;
          IF a.state='sending' AND a.lease_until<=clock_timestamp() AND EXISTS (
            SELECT FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action)
          ) THEN
            UPDATE integration.direct_action_outbox SET state='outcome_unknown',lease_token=NULL,lease_until=NULL,lease_worker=NULL
              WHERE (tenant_id,id)=(t,action);
            RETURN 'outcome_unknown';
          END IF;
          RETURN a.state;
        END $f$;
        REVOKE ALL ON FUNCTION platform.recover_direct_action(uuid,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox, integration.direct_action_attempt IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_attempt NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS(SELECT FROM integration.direct_action_outbox) OR EXISTS(SELECT FROM integration.direct_action_attempt) OR EXISTS (
            SELECT FROM pg_proc p CROSS JOIN LATERAL aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a
            WHERE p.oid='platform.recover_direct_action(uuid,uuid)'::regprocedure AND a.grantee<>p.proowner
          ) THEN RAISE EXCEPTION 'DIRECT_ACTION_RECOVERY_ROLLBACK_UNSAFE'; END IF;
        END $f$;
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_attempt FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.recover_direct_action(uuid,uuid);
        """);
}
