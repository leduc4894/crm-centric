using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Platform.Infrastructure.Persistence.Migrations;
[DbContext(typeof(PlatformDbContext))]
[Migration("20261201089100_DirectActionPermanentReconciliation")]
public sealed class DirectActionPermanentReconciliation : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE OR REPLACE FUNCTION platform.reconcile_direct_action(t uuid,action uuid,expected bigint,key uuid,outcome text,reason text,iss text,sub text,correlation uuid)
        RETURNS TABLE(status text,result_state text,result_version bigint,attempt_count bigint,result_correlation uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE a integration.direct_action_outbox%ROWTYPE; prior integration.direct_action_reconciliation%ROWTYPE;
                d integration.direct_connections%ROWTYPE; n bigint; first_permit timestamptz; next_state text;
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
            IF prior.outcome='confirmed_not_applied' AND NOT EXISTS(SELECT FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id,x.permanent_dedup_v1)=(t,action,true)) THEN RETURN QUERY SELECT 'fencing_required'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
            RETURN QUERY SELECT 'ok'::text,prior.result_state,prior.result_version,prior.attempt_count,prior.correlation_id; RETURN;
          END IF;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action);
          IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
          SELECT * INTO d FROM integration.direct_connections x WHERE (x.tenant_id,x.id)=(t,a.connection_id) FOR UPDATE;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          IF a.status_version<>expected THEN RETURN QUERY SELECT 'stale'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
          IF a.state<>'outcome_unknown' THEN RETURN QUERY SELECT 'conflict'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
          IF outcome='confirmed_not_applied' THEN
            IF NOT a.permanent_dedup_v1 THEN RETURN QUERY SELECT 'fencing_required'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
            IF a.ciphertext IS NULL THEN RETURN QUERY SELECT 'expired'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
            IF d.id IS NULL OR d.state<>'active' OR d.version<>a.connection_version OR d.base_url<>a.origin THEN
              RETURN QUERY SELECT 'inactive'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN;
            END IF;
            PERFORM 1 FROM integration.direct_action_grants g WHERE (g.tenant_id,g.connection_id,g.catalog_version,g.active,g.revision)=(t,a.connection_id,a.catalog_version,true,a.action_grant_revision) FOR SHARE;
            IF NOT FOUND THEN RETURN QUERY SELECT 'inactive'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
            PERFORM 1 FROM integration.direct_action_catalog c WHERE (c.tenant_id,c.connection_id,c.schema_version,c.active,c.permanent_dedup_v1)=(t,a.connection_id,a.catalog_version,true,true) FOR SHARE;
            IF NOT FOUND THEN RETURN QUERY SELECT 'inactive'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
            PERFORM 1 FROM integration.direct_credential_bindings c WHERE (c.tenant_id,c.connection_id,c.slot,c.status,c.version,c.reference_id)=(t,a.connection_id,'outbound-api-key','active',a.credential_version,a.credential_reference) FOR SHARE;
            IF NOT FOUND THEN RETURN QUERY SELECT 'inactive'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN; END IF;
            SELECT count(*),min(p.created_at) INTO n,first_permit FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action);
            IF n=0 OR n>=5 OR first_permit IS NULL OR clock_timestamp()+interval '10 seconds'>first_permit+interval '24 hours' THEN
              RETURN QUERY SELECT 'budget_exhausted'::text,NULL::text,NULL::bigint,NULL::bigint,NULL::uuid; RETURN;
            END IF;
            next_state='pending';
          ELSE
            next_state='succeeded';
          END IF;
          UPDATE integration.direct_action_outbox x SET state=next_state,status_correlation=correlation,lease_token=NULL,lease_until=NULL,lease_worker=NULL,retry_due=NULL WHERE (x.tenant_id,x.id)=(t,action) RETURNING * INTO a;
          SELECT count(*) INTO n FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action);
          INSERT INTO integration.direct_action_reconciliation(tenant_id,idempotency_key,action_id,outcome,reason,expected_version,actor_issuer,actor_subject,correlation_id,result_state,result_version,attempt_count)
            VALUES(t,key,action,outcome,reason,expected,iss,sub,correlation,a.state,a.status_version,n);
          RETURN QUERY SELECT 'ok'::text,a.state,a.status_version,n,correlation;
        END $f$;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DO $f$ BEGIN RAISE EXCEPTION 'DIRECT_ACTION_PERMANENT_RECONCILIATION_ROLLBACK_UNSAFE'; END $f$;
        """);
}
