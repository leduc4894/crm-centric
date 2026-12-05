using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201075000_DirectEventDispatchLeases")]
public sealed class DirectEventDispatchLeases : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        ALTER TABLE integration.direct_event_work
          ADD COLUMN lease_token uuid,
          ADD COLUMN lease_worker text,
          ADD COLUMN lease_until timestamptz,
          ADD CONSTRAINT direct_event_work_lease_state CHECK (
            (state='leased' AND lease_token IS NOT NULL AND lease_worker IS NOT NULL AND lease_until IS NOT NULL)
            OR (state<>'leased' AND lease_token IS NULL AND lease_worker IS NULL AND lease_until IS NULL));
        CREATE FUNCTION integration.claim_direct_event_work(t uuid, worker text, seconds integer)
        RETURNS TABLE(inbox_id uuid,workflow_id uuid,workflow_version integer,lease_token uuid)
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE chosen record; token uuid := gen_random_uuid();
        BEGIN
          IF t IS NULL OR worker IS NULL OR length(worker) NOT BETWEEN 1 AND 128 OR seconds NOT BETWEEN 1 AND 300 THEN
            RAISE EXCEPTION 'DIRECT_LEASE_ARGUMENT_INVALID';
          END IF;
          SELECT w.tenant_id,w.inbox_id,w.workflow_id,w.workflow_version INTO chosen
            FROM integration.direct_event_work w
            JOIN integration.direct_event_inbox i ON (i.tenant_id,i.id)=(w.tenant_id,w.inbox_id)
            JOIN integration.direct_connections c ON (c.tenant_id,c.id)=(i.tenant_id,i.connection_id)
            WHERE w.tenant_id=t AND c.state='active' AND
              (w.state='pending' OR (w.state='leased' AND w.lease_until<=clock_timestamp()))
            ORDER BY i.received_at,w.inbox_id,w.workflow_id,w.workflow_version
            FOR UPDATE OF c,w SKIP LOCKED LIMIT 1;
          IF NOT FOUND THEN RETURN; END IF;
          UPDATE integration.direct_event_work w SET state='leased',lease_token=token,lease_worker=worker,
            lease_until=clock_timestamp()+make_interval(secs=>seconds)
            WHERE (w.tenant_id,w.inbox_id,w.workflow_id,w.workflow_version)=
              (chosen.tenant_id,chosen.inbox_id,chosen.workflow_id,chosen.workflow_version);
          RETURN QUERY SELECT chosen.inbox_id::uuid,chosen.workflow_id::uuid,chosen.workflow_version::integer,token;
        END $f$;
        -- Owner-only primitive: caller must first obtain a durable downstream receipt.
        CREATE FUNCTION integration.complete_direct_event_work(t uuid,box uuid,flow uuid,ver integer,token uuid)
        RETURNS boolean LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE changed integer;
        BEGIN
          UPDATE integration.direct_event_work w SET state='completed',lease_token=NULL,lease_worker=NULL,lease_until=NULL
            WHERE (w.tenant_id,w.inbox_id,w.workflow_id,w.workflow_version)=(t,box,flow,ver)
              AND w.state='leased' AND w.lease_token=token AND w.lease_until>clock_timestamp();
          GET DIAGNOSTICS changed=ROW_COUNT;
          RETURN changed=1;
        END $f$;
        REVOKE ALL ON FUNCTION integration.claim_direct_event_work(uuid,text,integer) FROM PUBLIC;
        REVOKE ALL ON FUNCTION integration.complete_direct_event_work(uuid,uuid,uuid,integer,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_event_inbox,integration.direct_event_work IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_event_inbox NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS(SELECT FROM integration.direct_event_inbox) THEN RAISE EXCEPTION 'DIRECT_DISPATCH_ROLLBACK_UNSAFE'; END IF;
        END $f$;
        ALTER TABLE integration.direct_event_inbox FORCE ROW LEVEL SECURITY;
        DROP FUNCTION integration.complete_direct_event_work(uuid,uuid,uuid,integer,uuid);
        DROP FUNCTION integration.claim_direct_event_work(uuid,text,integer);
        ALTER TABLE integration.direct_event_work DROP CONSTRAINT direct_event_work_lease_state,
          DROP COLUMN lease_token,DROP COLUMN lease_worker,DROP COLUMN lease_until;
        """);
}
