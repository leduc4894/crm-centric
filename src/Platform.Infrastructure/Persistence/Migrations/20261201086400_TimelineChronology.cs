using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201086400_TimelineChronology")]
public sealed class TimelineChronology : Migration
{
    protected override void Up(MigrationBuilder migration)
    {
        migration.Sql(DirectEventAttachment.FinishFunction("""
            IF attached IS DISTINCT FROM contact AND NOT EXISTS (
                SELECT FROM crm.contacts x WHERE (x.tenant_id,x.id)=(t,contact)
            ) THEN
              RETURN QUERY SELECT 'NOT_FOUND',NULL::uuid; RETURN;
            END IF;
            """));
        migration.Sql("""
        -- Signed v1 cursors identify a tenant, contact and entry. Store their exact
        -- positions separately so arbitrary-length fractions fit a bounded cursor
        -- and deleting an anchor entry cannot invalidate a previously issued page.
        CREATE TABLE crm.timeline_positions (
            tenant_id uuid NOT NULL, contact_id uuid NOT NULL, entry_id uuid NOT NULL,
            sort_key text COLLATE "C" NOT NULL,
            PRIMARY KEY (tenant_id,contact_id,entry_id),
            FOREIGN KEY (tenant_id,contact_id) REFERENCES crm.contacts(tenant_id,id) ON DELETE CASCADE
        );
        -- Limit the indexed fraction to keep even maximum-size event times out of btree keys.
        CREATE INDEX timeline_positions_order ON crm.timeline_positions
            (tenant_id,contact_id,(left(sort_key,24)) DESC);
        ALTER TABLE crm.timeline_positions ENABLE ROW LEVEL SECURITY;
        ALTER TABLE crm.timeline_positions FORCE ROW LEVEL SECURITY;
        CREATE POLICY timeline_positions_tenant ON crm.timeline_positions
            USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
            WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON crm.timeline_positions FROM PUBLIC;

        CREATE FUNCTION crm.timeline_time_key(ts text) RETURNS text
        LANGUAGE plpgsql IMMUTABLE STRICT SET search_path=pg_catalog AS $f$
        DECLARE zone text; offset_minutes integer:=0; minutes bigint;
        BEGIN
          zone:=substring(ts FROM '[+-][0-9]{2}:[0-9]{2}$');
          IF zone IS NOT NULL THEN
            offset_minutes:=(substring(zone,2,2)::integer*60+right(zone,2)::integer)
                * CASE left(zone,1) WHEN '-' THEN -1 ELSE 1 END;
          END IF;
          minutes:=((make_date(left(ts,4)::integer,substring(ts,6,2)::integer,substring(ts,9,2)::integer)
                  - date '0001-01-01')::bigint+1)*1440
                  +substring(ts,12,2)::integer*60+substring(ts,15,2)::integer-offset_minutes;
          RETURN lpad(minutes::text,10,'0')||substring(ts,18,2)
                  ||rtrim(coalesce(substring(ts FROM '[.]([0-9]+)'),''),'0');
        END $f$;
        REVOKE ALL ON FUNCTION crm.timeline_time_key(text) FROM PUBLIC;
        CREATE FUNCTION crm.record_timeline_position() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          IF TG_OP='DELETE' THEN
            DELETE FROM crm.timeline_positions WHERE (tenant_id,contact_id,entry_id)=(OLD.tenant_id,OLD.contact_id,OLD.id);
            RETURN OLD;
          END IF;
          INSERT INTO crm.timeline_positions(tenant_id,contact_id,entry_id,sort_key)
            VALUES(NEW.tenant_id,NEW.contact_id,NEW.id,crm.timeline_time_key(coalesce(NEW.admitted_time,
                to_char(NEW.occurred_at AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'))))
            ON CONFLICT (tenant_id,contact_id,entry_id) DO UPDATE SET sort_key=excluded.sort_key;
          RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION crm.record_timeline_position() FROM PUBLIC;
        CREATE TRIGGER record_timeline_position AFTER INSERT OR UPDATE OF occurred_at,admitted_time ON crm.timeline_entries
            FOR EACH ROW EXECUTE FUNCTION crm.record_timeline_position();
        -- The v1 cursor already contains the complete timestamp of a note.
        CREATE TRIGGER remove_note_position AFTER DELETE ON crm.timeline_entries
            FOR EACH ROW WHEN (OLD.admitted_time IS NULL) EXECUTE FUNCTION crm.record_timeline_position();
        DO $f$
        DECLARE tenant uuid; prior text:=current_setting('crm.tenant_id',true);
        BEGIN
          FOR tenant IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',tenant::text,true);
            INSERT INTO crm.timeline_positions(tenant_id,contact_id,entry_id,sort_key)
              SELECT tenant_id,contact_id,id,crm.timeline_time_key(coalesce(admitted_time,
                    to_char(occurred_at AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"')))
              FROM crm.timeline_entries WHERE tenant_id=tenant;
          END LOOP;
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true);
        END $f$;
        """);
    }

    protected override void Down(MigrationBuilder migration)
    {
        migration.Sql(DirectEventAttachment.FinishFunction(checkConflict: ""));
        migration.Sql("""
        LOCK TABLE crm.timeline_entries,crm.timeline_positions IN ACCESS EXCLUSIVE MODE;
        DO $f$
        DECLARE tenant uuid; prior text:=current_setting('crm.tenant_id',true);
        BEGIN
          FOR tenant IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',tenant::text,true);
            IF EXISTS (SELECT FROM crm.timeline_positions p WHERE p.tenant_id=tenant AND NOT EXISTS
                (SELECT FROM crm.timeline_entries e WHERE (e.tenant_id,e.contact_id,e.id)=(p.tenant_id,p.contact_id,p.entry_id))) THEN
              RAISE EXCEPTION 'TIMELINE_CURSOR_ROLLBACK_UNSAFE';
            END IF;
          END LOOP;
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true);
        END $f$;
        DROP TRIGGER remove_note_position ON crm.timeline_entries;
        DROP TRIGGER record_timeline_position ON crm.timeline_entries;
        DROP FUNCTION crm.record_timeline_position(),crm.timeline_time_key(text);
        DROP TABLE crm.timeline_positions;
        """);
    }
}
