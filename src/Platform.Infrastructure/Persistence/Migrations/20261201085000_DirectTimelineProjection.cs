using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201085000_DirectTimelineProjection")]
public sealed class DirectTimelineProjection : Migration
{
    protected override void Up(MigrationBuilder migrations)
    {
        migrations.Sql("""
            CREATE TABLE integration.direct_event_projection_work (
              tenant_id uuid NOT NULL,
              inbox_id uuid NOT NULL,
              state text NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','leased','review','attached','payload_expired')),
              lease_token uuid,
              lease_until timestamptz,
              PRIMARY KEY(tenant_id,inbox_id),
              FOREIGN KEY(tenant_id,inbox_id) REFERENCES integration.direct_event_inbox(tenant_id,id),
              CHECK((state='leased')=(lease_token IS NOT NULL) AND (state='leased')=(lease_until IS NOT NULL))
            );
            CREATE TABLE integration.direct_projection_checkpoint (
              tenant_id uuid PRIMARY KEY REFERENCES platform.tenants(id),
              last_inbox_id uuid
            );
            ALTER TABLE integration.direct_event_projection_work ENABLE ROW LEVEL SECURITY;
            ALTER TABLE integration.direct_event_projection_work FORCE ROW LEVEL SECURITY;
            CREATE POLICY direct_projection_tenant ON integration.direct_event_projection_work
              USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
              WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
            ALTER TABLE integration.direct_projection_checkpoint ENABLE ROW LEVEL SECURITY;
            ALTER TABLE integration.direct_projection_checkpoint FORCE ROW LEVEL SECURITY;
            CREATE POLICY direct_projection_checkpoint_tenant ON integration.direct_projection_checkpoint
              USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
              WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
            REVOKE ALL ON integration.direct_event_projection_work,integration.direct_projection_checkpoint FROM PUBLIC;

            -- A connection can retire with pending CRM projection work. This work belongs to the
            -- accepted inbox and survives independently of subscriptions, credentials and disable.
            CREATE FUNCTION integration.enqueue_direct_projection() RETURNS trigger
            LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
            BEGIN
              INSERT INTO integration.direct_event_projection_work(tenant_id,inbox_id,state)
                VALUES(NEW.tenant_id,NEW.id,CASE WHEN NEW.ciphertext IS NULL THEN 'payload_expired' ELSE 'pending' END);
              RETURN NEW;
            END $f$;
            CREATE TRIGGER enqueue_direct_projection AFTER INSERT ON integration.direct_event_inbox
              FOR EACH ROW EXECUTE FUNCTION integration.enqueue_direct_projection();

            CREATE FUNCTION integration.backfill_direct_projection(t uuid,batch_size integer) RETURNS integer
            LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
            DECLARE cursor_id uuid; last_id uuid; scanned integer;
            BEGIN
              IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN
                RAISE insufficient_privilege;
              END IF;
              IF batch_size IS NULL OR batch_size NOT BETWEEN 1 AND 1000 THEN
                RAISE EXCEPTION 'DIRECT_PROJECTION_BATCH_INVALID' USING ERRCODE='22023';
              END IF;
              INSERT INTO integration.direct_projection_checkpoint(tenant_id) VALUES(t) ON CONFLICT DO NOTHING;
              SELECT last_inbox_id INTO cursor_id FROM integration.direct_projection_checkpoint WHERE tenant_id=t FOR UPDATE;
              WITH batch AS MATERIALIZED (
                SELECT i.id,i.ciphertext IS NULL AS expired FROM integration.direct_event_inbox i
                WHERE i.tenant_id=t AND (cursor_id IS NULL OR i.id>cursor_id)
                ORDER BY i.id LIMIT batch_size FOR UPDATE
              ), inserted AS (
                INSERT INTO integration.direct_event_projection_work(tenant_id,inbox_id,state)
                SELECT t,id,CASE WHEN expired THEN 'payload_expired' ELSE 'pending' END FROM batch
                ON CONFLICT (tenant_id,inbox_id) DO NOTHING
              )
              SELECT count(*),(SELECT id FROM batch ORDER BY id DESC LIMIT 1) INTO scanned,last_id FROM batch;
              IF scanned>0 THEN
                UPDATE integration.direct_projection_checkpoint SET last_inbox_id=last_id WHERE tenant_id=t;
              END IF;
              RETURN scanned;
            END $f$;
            REVOKE ALL ON FUNCTION integration.backfill_direct_projection(uuid,integer),integration.enqueue_direct_projection() FROM PUBLIC;
            -- Trigger installation holds a write-conflicting inbox lock through this migration.
            -- Earlier admissions are visible to the backfill; subsequent admissions run the trigger.
            DO $f$
            DECLARE t uuid; prior text:=current_setting('crm.tenant_id',true);
            BEGIN
              FOR t IN SELECT id FROM platform.tenants ORDER BY id LOOP
                PERFORM set_config('crm.tenant_id',t::text,true);
                WHILE integration.backfill_direct_projection(t,500)>0 LOOP END LOOP;
              END LOOP;
              PERFORM set_config('crm.tenant_id',coalesce(prior,''),true);
            END $f$;
            """);
        migrations.Sql(PurgeFunction(true));
    }

    private static string PurgeFunction(bool withProjection)
    {
        var projectionReady = withProjection ? """
            AND EXISTS (SELECT FROM integration.direct_event_projection_work p
              WHERE (p.tenant_id,p.inbox_id)=(i.tenant_id,i.id) AND p.state='attached')
            """ : "";
        return $$"""
            CREATE OR REPLACE FUNCTION integration.purge_direct_event_payloads(t uuid,batch_limit integer) RETURNS integer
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
                  {{projectionReady}}
                ORDER BY i.terminal_at,i.id FOR UPDATE SKIP LOCKED LIMIT batch_limit
              LOOP
                UPDATE integration.direct_event_inbox i SET ciphertext=NULL
                WHERE i.tenant_id=t AND i.id=target.id AND i.ciphertext IS NOT NULL AND NOT i.legal_hold
                  AND i.delivery_status='completed' AND i.terminal_at<=clock_timestamp()-interval '30 days'
                  AND NOT EXISTS (SELECT FROM integration.direct_event_work w
                    WHERE (w.tenant_id,w.inbox_id)=(i.tenant_id,i.id) AND w.state<>'completed')
                  {{projectionReady}};
                GET DIAGNOSTICS changed=ROW_COUNT; purged:=purged+changed;
              END LOOP;
              RETURN purged;
            END $f$;
            """;
    }

    protected override void Down(MigrationBuilder migrations)
    {
        migrations.Sql("""
            LOCK TABLE integration.direct_event_inbox,integration.direct_event_projection_work IN ACCESS EXCLUSIVE MODE;
            ALTER TABLE integration.direct_event_inbox NO FORCE ROW LEVEL SECURITY;
            DO $f$ BEGIN
              IF EXISTS(SELECT FROM integration.direct_event_inbox) THEN
                RAISE EXCEPTION 'DIRECT_PROJECTION_ROLLBACK_UNSAFE';
              END IF;
            END $f$;
            ALTER TABLE integration.direct_event_inbox FORCE ROW LEVEL SECURITY;
            DROP TRIGGER enqueue_direct_projection ON integration.direct_event_inbox;
            DROP FUNCTION integration.enqueue_direct_projection(),integration.backfill_direct_projection(uuid,integer);
            DROP TABLE integration.direct_projection_checkpoint,integration.direct_event_projection_work;
            """);
        migrations.Sql(PurgeFunction(false));
    }
}
