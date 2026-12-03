using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201076000_DirectEventRetention")]
public sealed class DirectEventRetention : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        ALTER TABLE integration.direct_event_inbox
          ADD COLUMN terminal_at timestamptz,
          ADD COLUMN legal_hold boolean NOT NULL DEFAULT false;
        -- Serialize work insertion against payload purge; work cannot be attached
        -- to a tombstone after the payload has gone.
        CREATE FUNCTION integration.direct_event_work_payload_guard() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE payload text;
        BEGIN
          SELECT i.ciphertext INTO payload FROM integration.direct_event_inbox i
            WHERE (i.tenant_id,i.id)=(NEW.tenant_id,NEW.inbox_id) FOR UPDATE;
          IF NOT FOUND OR payload IS NULL THEN RAISE EXCEPTION 'EVENT_PAYLOAD_EXPIRED'; END IF;
          RETURN NEW;
        END $f$;
        CREATE TRIGGER direct_event_work_payload_guard BEFORE INSERT OR UPDATE OF tenant_id,inbox_id
          ON integration.direct_event_work FOR EACH ROW EXECUTE FUNCTION integration.direct_event_work_payload_guard();
        CREATE OR REPLACE FUNCTION integration.complete_direct_event_work(t uuid,box uuid,flow uuid,ver integer,token uuid)
        RETURNS boolean LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE changed integer;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN
            RAISE EXCEPTION 'DIRECT_DISPATCH_ISOLATION_INVALID';
          END IF;
          PERFORM FROM integration.direct_event_inbox i WHERE (i.tenant_id,i.id)=(t,box) FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          UPDATE integration.direct_event_work w SET state='completed',lease_token=NULL,lease_worker=NULL,lease_until=NULL
            WHERE (w.tenant_id,w.inbox_id,w.workflow_id,w.workflow_version)=(t,box,flow,ver)
              AND w.state='leased' AND w.lease_token=token AND w.lease_until>clock_timestamp();
          GET DIAGNOSTICS changed=ROW_COUNT;
          IF changed=1 AND NOT EXISTS(SELECT FROM integration.direct_event_work w
              WHERE (w.tenant_id,w.inbox_id)=(t,box) AND w.state<>'completed') THEN
            UPDATE integration.direct_event_inbox i SET delivery_status='completed',terminal_at=clock_timestamp()
              WHERE (i.tenant_id,i.id)=(t,box);
          END IF;
          RETURN changed=1;
        END $f$;
        CREATE FUNCTION integration.purge_direct_event_payloads(t uuid, batch_limit integer) RETURNS integer
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE target record; purged integer:=0; changed integer;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN
            RAISE EXCEPTION 'DIRECT_RETENTION_ISOLATION_INVALID';
          END IF;
          IF t IS NULL OR batch_limit IS NULL OR batch_limit NOT BETWEEN 1 AND 1000 THEN
            RAISE EXCEPTION 'DIRECT_RETENTION_ARGUMENT_INVALID';
          END IF;
          FOR target IN SELECT i.id FROM integration.direct_event_inbox i
              WHERE i.tenant_id=t AND i.ciphertext IS NOT NULL AND NOT i.legal_hold
                AND i.delivery_status='completed' AND i.terminal_at<=clock_timestamp()-interval '30 days'
              ORDER BY i.terminal_at,i.id FOR UPDATE SKIP LOCKED LIMIT batch_limit
          LOOP
            -- Recheck in a separate statement after obtaining the inbox lock.
            UPDATE integration.direct_event_inbox i SET ciphertext=NULL
              WHERE i.tenant_id=t AND i.id=target.id AND i.ciphertext IS NOT NULL AND NOT i.legal_hold
                AND i.delivery_status='completed' AND i.terminal_at<=clock_timestamp()-interval '30 days'
                AND NOT EXISTS (SELECT FROM integration.direct_event_work w
                  WHERE (w.tenant_id,w.inbox_id)=(i.tenant_id,i.id) AND w.state<>'completed');
            GET DIAGNOSTICS changed=ROW_COUNT; purged:=purged+changed;
          END LOOP;
          RETURN purged;
        END $f$;
        REVOKE ALL ON FUNCTION integration.purge_direct_event_payloads(uuid,integer) FROM PUBLIC;
        REVOKE ALL ON FUNCTION integration.direct_event_work_payload_guard() FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_event_inbox,integration.direct_event_work IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_event_inbox NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS(SELECT FROM integration.direct_event_inbox) THEN RAISE EXCEPTION 'DIRECT_RETENTION_ROLLBACK_UNSAFE'; END IF;
        END $f$;
        ALTER TABLE integration.direct_event_inbox FORCE ROW LEVEL SECURITY;
        CREATE OR REPLACE FUNCTION integration.complete_direct_event_work(t uuid,box uuid,flow uuid,ver integer,token uuid)
        RETURNS boolean LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE changed integer;
        BEGIN
          UPDATE integration.direct_event_work w SET state='completed',lease_token=NULL,lease_worker=NULL,lease_until=NULL
            WHERE (w.tenant_id,w.inbox_id,w.workflow_id,w.workflow_version)=(t,box,flow,ver)
              AND w.state='leased' AND w.lease_token=token AND w.lease_until>clock_timestamp();
          GET DIAGNOSTICS changed=ROW_COUNT; RETURN changed=1;
        END $f$;
        DROP FUNCTION integration.purge_direct_event_payloads(uuid,integer);
        DROP TRIGGER direct_event_work_payload_guard ON integration.direct_event_work;
        DROP FUNCTION integration.direct_event_work_payload_guard();
        ALTER TABLE integration.direct_event_inbox DROP COLUMN terminal_at,DROP COLUMN legal_hold;
        """);
}
