using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Platform.Infrastructure.Persistence.Migrations;
[DbContext(typeof(PlatformDbContext))]
[Migration("20261201088200_DirectActionInFlightFence")]
public sealed class DirectActionInFlightFence : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox,integration.direct_action_attempt IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_attempt NO FORCE ROW LEVEL SECURITY;
        UPDATE integration.direct_action_outbox a SET state='outcome_unknown',retry_due=NULL,lease_token=NULL,lease_until=NULL,lease_worker=NULL,status_correlation=gen_random_uuid()
          WHERE a.state IN ('pending','leased') AND EXISTS(SELECT FROM integration.direct_action_attempt prior WHERE (prior.tenant_id,prior.action_id)=(a.tenant_id,a.id));
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_attempt FORCE ROW LEVEL SECURITY;
        CREATE OR REPLACE FUNCTION platform.finish_direct_action_before_permit(t uuid,action uuid,lease uuid,next_state text,correlation uuid) RETURNS boolean
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE actual text;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          IF action IS NULL OR lease IS NULL OR correlation IS NULL OR next_state IS NULL OR next_state NOT IN ('pending','terminal_failed') THEN RAISE EXCEPTION 'DIRECT_ACTION_RESULT_INVALID' USING ERRCODE='22023'; END IF;
          UPDATE integration.direct_action_outbox x SET state=CASE WHEN EXISTS(SELECT FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action)) THEN 'outcome_unknown' ELSE next_state END,
            lease_token=NULL,lease_until=NULL,lease_worker=NULL,status_correlation=correlation
            WHERE (x.tenant_id,x.id,x.state,x.lease_token)=(t,action,'leased',lease) AND x.lease_until>clock_timestamp() RETURNING x.state INTO actual;
          RETURN coalesce(actual=next_state,false);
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
              AND NOT EXISTS(SELECT FROM integration.direct_action_attempt prior WHERE (prior.tenant_id,prior.action_id)=(a.tenant_id,a.id))
              AND (a.state='pending' OR (a.state='leased' AND a.lease_until<=clock_timestamp()))
          ) ORDER BY d.id FOR UPDATE OF d SKIP LOCKED LOOP
            RETURN QUERY WITH next AS (
              SELECT a.id FROM integration.direct_action_outbox a JOIN integration.direct_action_grants g ON (g.tenant_id,g.connection_id,g.catalog_version)=(a.tenant_id,a.connection_id,a.catalog_version)
              WHERE a.tenant_id=t AND a.connection_id=conn AND a.connection_version=(SELECT d.version FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn)) AND g.active AND g.revision=a.action_grant_revision
                AND NOT EXISTS(SELECT FROM integration.direct_action_attempt prior WHERE (prior.tenant_id,prior.action_id)=(a.tenant_id,a.id))
              AND (a.state='pending' OR (a.state='leased' AND a.lease_until<=clock_timestamp()))
              ORDER BY a.created_at,a.id FOR UPDATE OF a SKIP LOCKED LIMIT 1
            ) UPDATE integration.direct_action_outbox a SET state='leased',lease_token=gen_random_uuid(),lease_until=clock_timestamp()+make_interval(secs=>seconds),lease_worker=worker
              FROM next WHERE (a.tenant_id,a.id)=(t,next.id) RETURNING a.id,a.lease_token;
            GET DIAGNOSTICS claimed = ROW_COUNT;
            IF claimed>0 THEN RETURN; END IF;
          END LOOP;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.permit_direct_action(t uuid,action uuid,lease uuid)
        RETURNS TABLE(status text,permit_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE conn uuid; a integration.direct_action_outbox%ROWTYPE; g integration.direct_action_grants%ROWTYPE; first_permit timestamptz; attempt_count integer;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          SELECT x.connection_id INTO conn FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action);
          IF NOT FOUND THEN RETURN QUERY SELECT 'unavailable'::text,NULL::uuid; RETURN; END IF;
          PERFORM 1 FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          SELECT * INTO g FROM integration.direct_action_grants x WHERE (x.tenant_id,x.connection_id,x.catalog_version)=(t,conn,a.catalog_version) FOR SHARE;
          IF NOT FOUND OR NOT g.active OR a.action_grant_revision IS NULL OR a.action_grant_revision<>g.revision THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          IF a.state='leased' AND a.lease_token=lease AND a.lease_until>clock_timestamp() THEN
            SELECT min(p.created_at),count(*) INTO first_permit,attempt_count FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action);
            IF attempt_count>0 AND (attempt_count>=5 OR clock_timestamp()+interval '10 seconds'>first_permit+make_interval(secs=>CASE WHEN a.delivery_guarantee='receiver_idempotent' THEN least(86400,a.dedup_retention_seconds) ELSE 86400 END)) THEN
              UPDATE integration.direct_action_outbox x SET state='outcome_unknown',lease_token=NULL,lease_until=NULL,lease_worker=NULL WHERE (x.tenant_id,x.id)=(t,action);
              RETURN QUERY SELECT 'expired'::text,NULL::uuid; RETURN;
            END IF;
          END IF;
          IF a.state='leased' AND a.lease_token=lease AND a.lease_until>clock_timestamp() AND EXISTS(
            SELECT FROM integration.direct_action_attempt prior WHERE (prior.tenant_id,prior.action_id)=(t,action)
          ) THEN
            UPDATE integration.direct_action_outbox x SET state='outcome_unknown',lease_token=NULL,lease_until=NULL,lease_worker=NULL,status_correlation=gen_random_uuid() WHERE (x.tenant_id,x.id)=(t,action);
            RETURN QUERY SELECT 'fencing_required'::text,NULL::uuid; RETURN;
          END IF;
          RETURN QUERY SELECT * FROM platform.unchecked_permit_direct_action(t,action,lease);
        END $f$;
        CREATE OR REPLACE FUNCTION platform.reconcile_direct_action(t uuid,action uuid,expected bigint,key uuid,outcome text,reason text,iss text,sub text,correlation uuid)
        RETURNS TABLE(status text,result_state text,result_version bigint,attempt_count bigint,result_correlation uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE a integration.direct_action_outbox%ROWTYPE; prior integration.direct_action_reconciliation%ROWTYPE;
                d integration.direct_connections%ROWTYPE; n bigint; next_state text;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          IF action IS NULL OR expected IS NULL OR expected<1 OR key IS NULL OR correlation IS NULL OR
             outcome IS NULL OR outcome NOT IN ('confirmed_success','confirmed_not_applied') OR reason IS NULL OR length(reason) NOT BETWEEN 1 AND 512
            THEN RAISE EXCEPTION 'DIRECT_ACTION_RECONCILIATION_INVALID' USING ERRCODE='22023'; END IF;
          PERFORM pg_advisory_xact_lock(hashtextextended(t::text||':'||key::text,0));
          SELECT * INTO prior FROM integration.direct_action_reconciliation r WHERE (r.tenant_id,r.idempotency_key)=(t,key);
          IF FOUND THEN
            IF (prior.action_id,prior.expected_version,prior.outcome,prior.reason) IS DISTINCT FROM (action,expected,outcome,reason)
              THEN RETURN QUERY SELECT 'conflict'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
            IF prior.outcome='confirmed_not_applied' THEN RETURN QUERY SELECT 'fencing_required'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
            RETURN QUERY SELECT 'ok'::text,prior.result_state,prior.result_version,prior.attempt_count,prior.correlation_id; RETURN;
          END IF;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action);
          IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
          SELECT * INTO d FROM integration.direct_connections x WHERE (x.tenant_id,x.id)=(t,a.connection_id) FOR UPDATE;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          IF a.status_version<>expected THEN RETURN QUERY SELECT 'stale'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
          IF a.state<>'outcome_unknown' THEN RETURN QUERY SELECT 'conflict'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
          IF outcome='confirmed_not_applied' THEN RETURN QUERY SELECT 'fencing_required'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
          next_state='succeeded';
          UPDATE integration.direct_action_outbox x SET state=next_state,status_correlation=correlation WHERE (x.tenant_id,x.id)=(t,action) RETURNING * INTO a;
          SELECT count(*) INTO n FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action);
          INSERT INTO integration.direct_action_reconciliation(tenant_id,idempotency_key,action_id,outcome,reason,expected_version,actor_issuer,actor_subject,correlation_id,result_state,result_version,attempt_count)
            VALUES(t,key,action,outcome,reason,expected,iss,sub,correlation,a.state,a.status_version,n);
          RETURN QUERY SELECT 'ok'::text,a.state,a.status_version,n,correlation;
        END $f$;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DO $f$ BEGIN RAISE EXCEPTION 'DIRECT_ACTION_IN_FLIGHT_FENCE_ROLLBACK_UNSAFE'; END $f$;
        """);
}
