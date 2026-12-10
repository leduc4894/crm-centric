using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Automatic replay is unavailable until a validated clock/suspend and network bound exists.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261201088100_DirectActionClockFence")]
public sealed class DirectActionClockFence : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox,integration.direct_action_attempt,integration.direct_action_reconciliation IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_attempt NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_reconciliation NO FORCE ROW LEVEL SECURITY;
        UPDATE integration.direct_action_outbox a SET state='outcome_unknown',retry_due=NULL,lease_token=NULL,lease_until=NULL,lease_worker=NULL
          WHERE a.state='retry_wait' OR (a.state='leased' AND EXISTS (
            SELECT FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(a.tenant_id,a.id) AND p.result='retry_wait'
              AND p.attempt=(SELECT max(q.attempt) FROM integration.direct_action_attempt q WHERE (q.tenant_id,q.action_id)=(a.tenant_id,a.id))
              AND NOT EXISTS(SELECT FROM integration.direct_action_reconciliation r WHERE (r.tenant_id,r.action_id)=(a.tenant_id,a.id)
                AND r.outcome='confirmed_not_applied' AND r.created_at>=coalesce(p.finished_at,p.created_at))
          ));
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_attempt FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_reconciliation FORCE ROW LEVEL SECURITY;
        CREATE OR REPLACE FUNCTION platform.retry_direct_action(t uuid,action uuid,lease uuid,permit uuid,delay_ms integer,correlation uuid) RETURNS text
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          IF action IS NULL OR lease IS NULL OR permit IS NULL OR correlation IS NULL OR delay_ms IS NULL OR delay_ms NOT BETWEEN 0 AND 300000 THEN RAISE EXCEPTION 'DIRECT_ACTION_RETRY_INVALID' USING ERRCODE='22023'; END IF;
          RETURN 'unsafe';
        END $f$;
        CREATE OR REPLACE FUNCTION platform.recover_direct_action(t uuid,action uuid) RETURNS text
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE a integration.direct_action_outbox%ROWTYPE; n integer; corr uuid;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          IF NOT FOUND THEN RETURN 'unavailable'; END IF;
          IF a.state='retry_wait' OR (a.state='sending' AND a.lease_until<=clock_timestamp()) THEN
            SELECT count(*) INTO n FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action);
            IF n=0 THEN RETURN a.state; END IF;
            corr=gen_random_uuid();
            UPDATE integration.direct_action_attempt p SET result='outcome_unknown',correlation_id=corr,finished_at=clock_timestamp()
              WHERE (p.tenant_id,p.action_id,p.attempt)=(t,action,n) AND p.result IS NULL;
            UPDATE integration.direct_action_outbox x SET state='outcome_unknown',retry_due=NULL,lease_token=NULL,lease_until=NULL,lease_worker=NULL,status_correlation=corr
              WHERE (x.tenant_id,x.id)=(t,action);
            RETURN 'outcome_unknown';
          END IF;
          RETURN a.state;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.claim_direct_action(t uuid,worker text,seconds integer)
        RETURNS TABLE(action_id uuid,lease_token uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE conn uuid; claimed integer;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          IF worker IS NULL OR length(worker) NOT BETWEEN 1 AND 128 OR seconds IS NULL OR seconds NOT BETWEEN 1 AND 300 THEN RAISE EXCEPTION 'DIRECT_ACTION_LEASE_ARGUMENT_INVALID' USING ERRCODE='22023'; END IF;
          FOR conn IN SELECT d.id FROM integration.direct_connections d WHERE d.tenant_id=t AND d.state='active' AND EXISTS (
            SELECT FROM integration.direct_action_outbox a JOIN integration.direct_action_grants g ON (g.tenant_id,g.connection_id,g.catalog_version)=(a.tenant_id,a.connection_id,a.catalog_version)
            WHERE (a.tenant_id,a.connection_id,a.connection_version)=(t,d.id,d.version) AND g.active AND g.revision=a.action_grant_revision
              AND (a.state='pending' OR (a.state='leased' AND a.lease_until<=clock_timestamp()))
          ) ORDER BY d.id FOR UPDATE OF d SKIP LOCKED LOOP
            RETURN QUERY WITH next AS (
              SELECT a.id FROM integration.direct_action_outbox a JOIN integration.direct_action_grants g ON (g.tenant_id,g.connection_id,g.catalog_version)=(a.tenant_id,a.connection_id,a.catalog_version)
              WHERE a.tenant_id=t AND a.connection_id=conn AND a.connection_version=(SELECT d.version FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn)) AND g.active AND g.revision=a.action_grant_revision
                AND (a.state='pending' OR (a.state='leased' AND a.lease_until<=clock_timestamp()))
              ORDER BY a.created_at,a.id FOR UPDATE OF a SKIP LOCKED LIMIT 1
            ) UPDATE integration.direct_action_outbox a SET state='leased',lease_token=gen_random_uuid(),lease_until=clock_timestamp()+make_interval(secs=>seconds),lease_worker=worker
              FROM next WHERE (a.tenant_id,a.id)=(t,next.id) RETURNING a.id,a.lease_token;
            GET DIAGNOSTICS claimed = ROW_COUNT;
            IF claimed>0 THEN RETURN; END IF;
          END LOOP;
        END $f$;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DO $f$ BEGIN RAISE EXCEPTION 'DIRECT_ACTION_CLOCK_FENCE_ROLLBACK_UNSAFE'; END $f$;
        """);
}
