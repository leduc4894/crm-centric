using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Platform.Infrastructure.Persistence.Migrations;
[DbContext(typeof(PlatformDbContext))]
[Migration("20261201089000_DirectActionPermanentRetry")]
public sealed class DirectActionPermanentRetry : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE OR REPLACE FUNCTION platform.retry_direct_action(t uuid,action uuid,lease uuid,permit uuid,delay_ms integer,correlation uuid) RETURNS text
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE a integration.direct_action_outbox%ROWTYPE; first_permit timestamptz; n integer; changed integer;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          IF action IS NULL OR lease IS NULL OR permit IS NULL OR correlation IS NULL OR delay_ms IS NULL OR delay_ms NOT BETWEEN 0 AND 300000 THEN RAISE EXCEPTION 'DIRECT_ACTION_RETRY_INVALID' USING ERRCODE='22023'; END IF;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          IF NOT FOUND OR a.state<>'sending' OR a.lease_token IS DISTINCT FROM lease OR a.lease_until<=clock_timestamp() THEN RETURN 'stale'; END IF;
          SELECT min(p.created_at),count(*) INTO first_permit,n FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action);
          IF NOT a.permanent_dedup_v1 OR n>=5 OR first_permit IS NULL OR
             clock_timestamp()+make_interval(secs=>(delay_ms/1000.0)+10)>first_permit+interval '24 hours'
            THEN RETURN 'unsafe'; END IF;
          UPDATE integration.direct_action_attempt p SET result='retry_wait',correlation_id=correlation,finished_at=clock_timestamp()
            WHERE (p.tenant_id,p.action_id,p.permit_id)=(t,action,permit) AND p.result IS NULL;
          GET DIAGNOSTICS changed=ROW_COUNT;
          IF changed<>1 THEN RETURN 'stale'; END IF;
          UPDATE integration.direct_action_outbox x SET state='retry_wait',retry_due=clock_timestamp()+make_interval(secs=>delay_ms/1000.0),lease_token=NULL,lease_until=NULL,lease_worker=NULL
            WHERE (x.tenant_id,x.id)=(t,action);
          RETURN 'retry_wait';
        END $f$;
        CREATE OR REPLACE FUNCTION platform.recover_direct_action(t uuid,action uuid) RETURNS text
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE a integration.direct_action_outbox%ROWTYPE; first_permit timestamptz; n integer; wait_seconds double precision; next_state text; corr uuid;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          IF NOT FOUND THEN RETURN 'unavailable'; END IF;
          IF a.state<>'sending' OR a.lease_until>clock_timestamp() THEN RETURN a.state; END IF;
          SELECT min(p.created_at),count(*) INTO first_permit,n FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action);
          IF n=0 THEN RETURN a.state; END IF;
          wait_seconds=random()*least(300.0,power(2.0,n-1));
          IF a.permanent_dedup_v1 AND n<5 AND
            clock_timestamp()+make_interval(secs=>wait_seconds+10)<=first_permit+interval '24 hours'
          THEN next_state='retry_wait'; ELSE next_state='outcome_unknown'; END IF;
          corr=gen_random_uuid();
          UPDATE integration.direct_action_attempt p SET result=next_state,correlation_id=corr,finished_at=clock_timestamp()
            WHERE (p.tenant_id,p.action_id,p.attempt)=(t,action,n) AND p.result IS NULL;
          UPDATE integration.direct_action_outbox x SET state=next_state,retry_due=CASE WHEN next_state='retry_wait' THEN clock_timestamp()+make_interval(secs=>wait_seconds) ELSE NULL END,
            lease_token=NULL,lease_until=NULL,lease_worker=NULL WHERE (x.tenant_id,x.id)=(t,action);
          RETURN next_state;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.read_direct_action_retry_context(t uuid,action uuid,lease uuid,permit uuid)
        RETURNS TABLE(attempt_count bigint,first_permit timestamptz,retention_seconds integer)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          RETURN QUERY SELECT count(p.attempt),min(p.created_at),CASE WHEN a.permanent_dedup_v1 THEN 86400 ELSE a.dedup_retention_seconds END FROM integration.direct_action_outbox a
            JOIN integration.direct_action_attempt p ON (p.tenant_id,p.action_id)=(a.tenant_id,a.id)
            WHERE (a.tenant_id,a.id,a.state,a.lease_token)=(t,action,'sending',lease) AND (a.permanent_dedup_v1 OR a.delivery_guarantee='receiver_idempotent')
              AND a.lease_until>clock_timestamp() AND EXISTS(SELECT FROM integration.direct_action_attempt last WHERE (last.tenant_id,last.action_id,last.permit_id)=(t,action,permit) AND last.result IS NULL)
            GROUP BY a.dedup_retention_seconds,a.permanent_dedup_v1;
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
              AND (a.permanent_dedup_v1 OR NOT EXISTS(SELECT FROM integration.direct_action_attempt prior WHERE (prior.tenant_id,prior.action_id)=(a.tenant_id,a.id)))
              AND (a.state='pending' OR (a.permanent_dedup_v1 AND a.state='retry_wait' AND a.retry_due<=clock_timestamp()) OR (a.state='leased' AND a.lease_until<=clock_timestamp()))
          ) ORDER BY d.id FOR UPDATE OF d SKIP LOCKED LOOP
            RETURN QUERY WITH next AS (
              SELECT a.id FROM integration.direct_action_outbox a JOIN integration.direct_action_grants g ON (g.tenant_id,g.connection_id,g.catalog_version)=(a.tenant_id,a.connection_id,a.catalog_version)
              WHERE a.tenant_id=t AND a.connection_id=conn AND a.connection_version=(SELECT d.version FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn)) AND g.active AND g.revision=a.action_grant_revision
                AND (a.permanent_dedup_v1 OR NOT EXISTS(SELECT FROM integration.direct_action_attempt prior WHERE (prior.tenant_id,prior.action_id)=(a.tenant_id,a.id)))
              AND (a.state='pending' OR (a.permanent_dedup_v1 AND a.state='retry_wait' AND a.retry_due<=clock_timestamp()) OR (a.state='leased' AND a.lease_until<=clock_timestamp()))
              ORDER BY a.created_at,a.id FOR UPDATE OF a SKIP LOCKED LIMIT 1
            ) UPDATE integration.direct_action_outbox a SET state='leased',lease_token=gen_random_uuid(),lease_until=clock_timestamp()+make_interval(secs=>seconds),lease_worker=worker
              FROM next WHERE (a.tenant_id,a.id)=(t,next.id) RETURNING a.id,a.lease_token;
            GET DIAGNOSTICS claimed = ROW_COUNT;
            IF claimed>0 THEN RETURN; END IF;
          END LOOP;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.permit_direct_action_permanent_v1(t uuid,action uuid,lease uuid)
        RETURNS TABLE(status text,permit_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE conn uuid; a integration.direct_action_outbox%ROWTYPE; g integration.direct_action_grants%ROWTYPE; first_permit timestamptz; attempt_count integer;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          SELECT x.connection_id INTO conn FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action);
          IF NOT FOUND THEN RETURN QUERY SELECT 'unavailable'::text,NULL::uuid; RETURN; END IF;
          PERFORM 1 FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          IF NOT a.permanent_dedup_v1 THEN RETURN QUERY SELECT 'capability_required'::text,NULL::uuid; RETURN; END IF;
          SELECT * INTO g FROM integration.direct_action_grants x WHERE (x.tenant_id,x.connection_id,x.catalog_version)=(t,conn,a.catalog_version) FOR SHARE;
          IF NOT FOUND OR NOT g.active OR a.action_grant_revision IS NULL OR a.action_grant_revision<>g.revision THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          PERFORM 1 FROM integration.direct_action_catalog c WHERE (c.tenant_id,c.connection_id,c.schema_version,c.active,c.permanent_dedup_v1)=(t,conn,a.catalog_version,true,true) FOR SHARE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          IF a.state='leased' AND a.lease_token=lease AND a.lease_until>clock_timestamp() THEN
            SELECT min(p.created_at),count(*) INTO first_permit,attempt_count FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action);
            IF attempt_count>0 AND (attempt_count>=5 OR clock_timestamp()+interval '10 seconds'>first_permit+make_interval(secs=>CASE WHEN a.delivery_guarantee='receiver_idempotent' THEN least(86400,a.dedup_retention_seconds) ELSE 86400 END)) THEN
              UPDATE integration.direct_action_outbox x SET state='outcome_unknown',lease_token=NULL,lease_until=NULL,lease_worker=NULL WHERE (x.tenant_id,x.id)=(t,action);
              RETURN QUERY SELECT 'expired'::text,NULL::uuid; RETURN;
            END IF;
          END IF;
          RETURN QUERY SELECT * FROM platform.unchecked_permit_direct_action(t,action,lease);
        END $f$;
        CREATE OR REPLACE FUNCTION platform.finish_direct_action_before_permit(t uuid,action uuid,lease uuid,next_state text,correlation uuid) RETURNS boolean
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE actual text;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          IF action IS NULL OR lease IS NULL OR correlation IS NULL OR next_state IS NULL OR next_state NOT IN ('pending','terminal_failed') THEN RAISE EXCEPTION 'DIRECT_ACTION_RESULT_INVALID' USING ERRCODE='22023'; END IF;
          UPDATE integration.direct_action_outbox x SET state=CASE WHEN EXISTS(SELECT FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action)) AND NOT (x.permanent_dedup_v1 AND next_state='pending') THEN 'outcome_unknown' ELSE next_state END,
            lease_token=NULL,lease_until=NULL,lease_worker=NULL,status_correlation=correlation
            WHERE (x.tenant_id,x.id,x.state,x.lease_token)=(t,action,'leased',lease) AND x.lease_until>clock_timestamp() RETURNING x.state INTO actual;
          RETURN coalesce(actual=next_state,false);
        END $f$;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DO $f$ BEGIN RAISE EXCEPTION 'DIRECT_ACTION_PERMANENT_RETRY_ROLLBACK_UNSAFE'; END $f$;
        """);
}
