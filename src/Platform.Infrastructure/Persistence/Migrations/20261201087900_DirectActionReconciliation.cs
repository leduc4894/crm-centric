using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201087900_DirectActionReconciliation")]
public sealed class DirectActionReconciliation : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE TABLE integration.direct_action_reconciliation (
          tenant_id uuid NOT NULL, idempotency_key uuid NOT NULL, action_id uuid NOT NULL,
          outcome text NOT NULL CHECK(outcome IN ('confirmed_success','confirmed_not_applied')),
          reason text NOT NULL CHECK(length(reason) BETWEEN 1 AND 512), expected_version bigint NOT NULL,
          actor_issuer text NOT NULL, actor_subject text NOT NULL, correlation_id uuid NOT NULL,
          result_state text NOT NULL, result_version bigint NOT NULL, attempt_count bigint NOT NULL,
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(), PRIMARY KEY(tenant_id,idempotency_key),
          FOREIGN KEY(tenant_id,action_id) REFERENCES integration.direct_action_outbox(tenant_id,id)
        );
        ALTER TABLE integration.direct_action_reconciliation ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_reconciliation FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_action_reconciliation_tenant ON integration.direct_action_reconciliation
          USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.direct_action_reconciliation FROM PUBLIC;
        CREATE FUNCTION platform.reconcile_direct_action(t uuid,action uuid,expected bigint,key uuid,outcome text,reason text,iss text,sub text,correlation uuid)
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
            RETURN QUERY SELECT 'ok'::text,prior.result_state,prior.result_version,prior.attempt_count,prior.correlation_id; RETURN;
          END IF;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action);
          IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
          SELECT * INTO d FROM integration.direct_connections x WHERE (x.tenant_id,x.id)=(t,a.connection_id) FOR UPDATE;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          IF a.status_version<>expected THEN RETURN QUERY SELECT 'stale'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
          IF a.state<>'outcome_unknown' THEN RETURN QUERY SELECT 'conflict'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
          IF outcome='confirmed_not_applied' THEN
            IF a.ciphertext IS NULL THEN RETURN QUERY SELECT 'expired'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
            IF d.state<>'active' OR d.version<>a.connection_version OR NOT EXISTS (
              SELECT FROM integration.direct_action_grants g WHERE (g.tenant_id,g.connection_id,g.catalog_version,g.revision,g.active)=(t,a.connection_id,a.catalog_version,a.action_grant_revision,true)
            ) THEN RETURN QUERY SELECT 'inactive'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
            next_state='pending';
          ELSE next_state='succeeded'; END IF;
          UPDATE integration.direct_action_outbox x SET state=next_state,status_correlation=correlation WHERE (x.tenant_id,x.id)=(t,action) RETURNING * INTO a;
          SELECT count(*) INTO n FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action);
          INSERT INTO integration.direct_action_reconciliation(tenant_id,idempotency_key,action_id,outcome,reason,expected_version,actor_issuer,actor_subject,correlation_id,result_state,result_version,attempt_count)
            VALUES(t,key,action,outcome,reason,expected,iss,sub,correlation,a.state,a.status_version,n);
          RETURN QUERY SELECT 'ok'::text,a.state,a.status_version,n,correlation;
        END $f$;
        REVOKE ALL ON FUNCTION platform.reconcile_direct_action(uuid,uuid,bigint,uuid,text,text,text,text,uuid) FROM PUBLIC;
        CREATE OR REPLACE FUNCTION platform.read_direct_action_status(t uuid,action uuid,iss text,sub text)
        RETURNS TABLE(id uuid,state text,attempt_count bigint,reason_token text,correlation uuid,version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          RETURN QUERY SELECT a.id,a.state,(SELECT count(*) FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(a.tenant_id,a.id)),
            CASE a.state WHEN 'outcome_unknown' THEN 'DIRECT_ACTION_OUTCOME_UNKNOWN' WHEN 'terminal_failed' THEN 'DIRECT_ACTION_TERMINAL_FAILURE' ELSE 'OK' END,
            COALESCE((SELECT events.correlation FROM (
              SELECT p.correlation_id AS correlation,p.finished_at AS happened FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(a.tenant_id,a.id) AND p.correlation_id IS NOT NULL AND p.finished_at IS NOT NULL
              UNION ALL SELECT r.correlation_id,r.created_at FROM integration.direct_action_reconciliation r WHERE (r.tenant_id,r.action_id)=(a.tenant_id,a.id)
            ) events ORDER BY events.happened DESC LIMIT 1),a.status_correlation),a.status_version
            FROM integration.direct_action_outbox a WHERE (a.tenant_id,a.id)=(t,action);
        END $f$;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox,integration.direct_action_reconciliation IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_reconciliation NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.direct_action_outbox) OR EXISTS(SELECT FROM integration.direct_action_reconciliation) OR EXISTS (
          SELECT FROM pg_proc p CROSS JOIN LATERAL aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a
            WHERE p.oid='platform.reconcile_direct_action(uuid,uuid,bigint,uuid,text,text,text,text,uuid)'::regprocedure AND a.grantee<>p.proowner
        ) THEN RAISE EXCEPTION 'DIRECT_ACTION_RECONCILIATION_ROLLBACK_UNSAFE'; END IF; END $f$;
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.reconcile_direct_action(uuid,uuid,bigint,uuid,text,text,text,text,uuid);
        CREATE OR REPLACE FUNCTION platform.read_direct_action_status(t uuid,action uuid,iss text,sub text)
        RETURNS TABLE(id uuid,state text,attempt_count bigint,reason_token text,correlation uuid,version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          RETURN QUERY SELECT a.id,a.state,(SELECT count(*) FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(a.tenant_id,a.id)),
            CASE a.state WHEN 'outcome_unknown' THEN 'DIRECT_ACTION_OUTCOME_UNKNOWN' WHEN 'terminal_failed' THEN 'DIRECT_ACTION_TERMINAL_FAILURE' ELSE 'OK' END,
            COALESCE((SELECT p.correlation_id FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(a.tenant_id,a.id) AND p.correlation_id IS NOT NULL ORDER BY p.attempt DESC LIMIT 1),a.status_correlation),a.status_version
            FROM integration.direct_action_outbox a WHERE (a.tenant_id,a.id)=(t,action);
        END $f$;
        DROP TABLE integration.direct_action_reconciliation;
        """);
}
