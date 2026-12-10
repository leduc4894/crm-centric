using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201087100_DirectActionPermit")]
public sealed class DirectActionPermit : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        ALTER TABLE integration.direct_action_outbox ADD COLUMN lease_token uuid, ADD COLUMN lease_until timestamptz, ADD COLUMN lease_worker text;
        CREATE FUNCTION platform.claim_direct_action(t uuid, worker text, seconds integer)
        RETURNS TABLE(action_id uuid,lease_token uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          IF worker IS NULL OR length(worker) NOT BETWEEN 1 AND 128 OR seconds IS NULL OR seconds NOT BETWEEN 1 AND 300 THEN RAISE EXCEPTION 'DIRECT_ACTION_LEASE_ARGUMENT_INVALID' USING ERRCODE='22023'; END IF;
          RETURN QUERY WITH next AS (
            SELECT a.id FROM integration.direct_action_outbox a WHERE a.tenant_id=t
              AND (a.state='pending' OR (a.state='leased' AND a.lease_until<=clock_timestamp()))
              ORDER BY a.created_at,a.id FOR UPDATE SKIP LOCKED LIMIT 1
          ) UPDATE integration.direct_action_outbox a SET state='leased',lease_token=gen_random_uuid(),
              lease_until=clock_timestamp()+make_interval(secs=>seconds),lease_worker=worker
            FROM next WHERE a.tenant_id=t AND a.id=next.id RETURNING a.id,a.lease_token;
        END $f$;
        CREATE FUNCTION platform.permit_direct_action(t uuid, action uuid, lease uuid)
        RETURNS TABLE(status text,permit_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE a integration.direct_action_outbox%ROWTYPE; d integration.direct_connections%ROWTYPE;
                cat integration.direct_action_catalog%ROWTYPE; b integration.direct_credential_bindings%ROWTYPE;
                connection uuid; permit uuid; attempt_no integer;
        BEGIN
          IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          IF action IS NULL OR lease IS NULL THEN RAISE EXCEPTION 'DIRECT_ACTION_PERMIT_ARGUMENT_INVALID' USING ERRCODE='22023'; END IF;
          SELECT x.connection_id INTO connection FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action);
          IF NOT FOUND THEN RETURN QUERY SELECT 'unavailable'::text,NULL::uuid; RETURN; END IF;
          SELECT * INTO d FROM integration.direct_connections x WHERE (x.tenant_id,x.id)=(t,connection) FOR UPDATE;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          IF a.id IS NULL OR a.state<>'leased' OR a.lease_token IS DISTINCT FROM lease OR a.lease_until<=clock_timestamp() THEN RETURN QUERY SELECT 'unavailable'::text,NULL::uuid; RETURN; END IF;
          IF d.id IS NULL OR d.state<>'active' OR d.version<>a.connection_version OR d.base_url<>a.origin THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          SELECT * INTO cat FROM integration.direct_action_catalog x WHERE (x.tenant_id,x.connection_id,x.schema_version,x.active)=(t,connection,a.catalog_version,true) FOR SHARE;
          IF NOT FOUND OR (cat.method,cat.path,cat.input_schema,cat.output_schema,cat.delivery_guarantee,cat.completion_guarantee,cat.dedup_retention_seconds)
             IS DISTINCT FROM (a.method,a.path,a.input_schema,a.output_schema,a.delivery_guarantee,a.completion_guarantee,a.dedup_retention_seconds) THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          SELECT * INTO b FROM integration.direct_credential_bindings x WHERE (x.tenant_id,x.connection_id,x.slot,x.status)=(t,connection,'outbound-api-key','active') FOR SHARE;
          IF NOT FOUND OR (b.version,b.reference_id) IS DISTINCT FROM (a.credential_version,a.credential_reference) THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          SELECT count(*)+1 INTO attempt_no FROM integration.direct_action_attempt x WHERE (x.tenant_id,x.action_id)=(t,action);
          IF attempt_no>5 THEN RETURN QUERY SELECT 'unavailable'::text,NULL::uuid; RETURN; END IF;
          permit=gen_random_uuid();
          INSERT INTO integration.direct_action_attempt(tenant_id,action_id,attempt,permit_id) VALUES(t,action,attempt_no,permit);
          UPDATE integration.direct_action_outbox x SET state='sending' WHERE (x.tenant_id,x.id)=(t,action);
          RETURN QUERY SELECT 'permitted'::text,permit;
        END $f$;
        REVOKE ALL ON FUNCTION platform.claim_direct_action(uuid,text,integer),platform.permit_direct_action(uuid,uuid,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox, integration.direct_action_attempt IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_attempt NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.direct_action_outbox) OR EXISTS(SELECT FROM integration.direct_action_attempt) THEN
          RAISE EXCEPTION 'DIRECT_ACTION_PERMIT_ROLLBACK_UNSAFE'; END IF; END $f$;
        DROP FUNCTION platform.permit_direct_action(uuid,uuid,uuid);
        DROP FUNCTION platform.claim_direct_action(uuid,text,integer);
        ALTER TABLE integration.direct_action_outbox DROP COLUMN lease_token, DROP COLUMN lease_until, DROP COLUMN lease_worker;
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_attempt FORCE ROW LEVEL SECURITY;
        """);
}
