using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201086300_DirectEventAttachment")]
public sealed class DirectEventAttachment : Migration
{
    private const string PriorActions = DirectConnectionRetirement.PriorActions + ",'connection.retired'";

    protected override void Up(MigrationBuilder migration) => migration.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}},'event.attached'));
        ALTER TABLE crm.timeline_entries ADD COLUMN admitted_time text;
        ALTER TABLE integration.direct_event_projection_work
          ADD COLUMN attach_token uuid, ADD COLUMN attach_until timestamptz;
        CREATE FUNCTION integration.clear_direct_attachment_lease() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          NEW.attach_token:=NULL;
          NEW.attach_until:=NULL;
          RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION integration.clear_direct_attachment_lease() FROM PUBLIC;
        CREATE TRIGGER clear_direct_attachment_lease BEFORE UPDATE OF state ON integration.direct_event_projection_work
          FOR EACH ROW WHEN (OLD.state IS DISTINCT FROM NEW.state) EXECUTE FUNCTION integration.clear_direct_attachment_lease();
        CREATE FUNCTION platform.begin_direct_attachment(t uuid, box uuid, iss text, sub text)
        RETURNS TABLE(token uuid, connection_id uuid, ciphertext text, source text, event_type text, pointer text,
                      body_hash bytea, attached_contact uuid, entry_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          -- All confirmers of the same immutable review may share this bounded lease.
          UPDATE integration.direct_event_projection_work p SET attach_token=gen_random_uuid(),
            attach_until=clock_timestamp()+interval '2 minutes'
            WHERE (p.tenant_id,p.inbox_id)=(t,box) AND p.state='review'
              AND (p.attach_until IS NULL OR p.attach_until<=clock_timestamp());
          RETURN QUERY SELECT p.attach_token,i.connection_id,
              CASE WHEN p.state='review' THEN i.ciphertext END,c.source,c.event_type,c.email_pointer,
              i.body_hash,e.contact_id,e.id
            FROM integration.direct_event_projection_work p
            JOIN integration.direct_event_inbox i ON (i.tenant_id,i.id)=(t,p.inbox_id)
            JOIN integration.direct_event_catalog c ON (c.tenant_id,c.connection_id,c.schema_version)=(t,i.connection_id,i.schema_version)
            LEFT JOIN crm.timeline_entries e ON p.state='attached' AND (e.tenant_id,e.inbox_id,e.entry_kind)=(t,box,'external_event')
            WHERE (p.tenant_id,p.inbox_id)=(t,box) AND p.state IN ('attached','review');
        END $f$;
        {{FinishFunction(checkConflict: "")}}
        REVOKE ALL ON FUNCTION platform.begin_direct_attachment(uuid,uuid,text,text),
          platform.finish_direct_attachment(uuid,uuid,uuid,bigint,text,text,text,uuid,bytea,text,text) FROM PUBLIC;
        """);

    internal static string FinishFunction(string checkConflict) => $$"""
        CREATE OR REPLACE FUNCTION platform.finish_direct_attachment(t uuid, box uuid, contact uuid, expected bigint, iss text,
            sub text, correlation text, token uuid, digest bytea, email text, event_time text)
        RETURNS TABLE(reason text,entry_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE w integration.direct_event_projection_work%ROWTYPE; i integration.direct_event_inbox%ROWTYPE;
          c crm.contacts%ROWTYPE; attached uuid; entry uuid; event_source text; event_type text; instant timestamptz;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          SELECT * INTO i FROM integration.direct_event_inbox b WHERE (b.tenant_id,b.id)=(t,box) FOR SHARE;
          SELECT * INTO w FROM integration.direct_event_projection_work p WHERE (p.tenant_id,p.inbox_id)=(t,box) FOR UPDATE;
          IF w.state='attached' THEN
            SELECT e.contact_id,e.id INTO attached,entry FROM crm.timeline_entries e
              WHERE (e.tenant_id,e.inbox_id,e.entry_kind)=(t,box,'external_event');
            {{checkConflict}}
            RETURN QUERY SELECT CASE WHEN attached=contact THEN 'OK' ELSE 'EVENT_ALREADY_ATTACHED' END,entry; RETURN;
          END IF;
          IF w.state IS DISTINCT FROM 'review' OR token IS NULL OR w.attach_token IS DISTINCT FROM token
             OR w.attach_until<=clock_timestamp() OR digest IS NULL OR w.ciphertext_digest IS DISTINCT FROM digest
             OR sha256(convert_to(i.ciphertext,'UTF8')) IS DISTINCT FROM digest OR w.occurred_at_text IS DISTINCT FROM event_time THEN
            RETURN QUERY SELECT 'EVENT_REVIEW_UNAVAILABLE',NULL::uuid; RETURN;
          END IF;
          SELECT * INTO c FROM crm.contacts x WHERE (x.tenant_id,x.id)=(t,contact) FOR UPDATE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'NOT_FOUND',NULL::uuid; RETURN; END IF;
          IF c.deleted_at IS NOT NULL OR expected IS DISTINCT FROM c.version OR email IS NULL
              OR c.email_normalized IS DISTINCT FROM lower(btrim(email))
              OR (w.candidate_id IS NOT NULL AND contact IS DISTINCT FROM w.candidate_id) THEN
            RETURN QUERY SELECT 'VERSION_CONFLICT',NULL::uuid; RETURN;
          END IF;
          SELECT cat.source,cat.event_type INTO event_source,event_type FROM integration.direct_event_catalog cat
            WHERE (cat.tenant_id,cat.connection_id,cat.schema_version)=(t,i.connection_id,i.schema_version);
          -- The order key carries UTC minutes even for RFC3339 offsets outside the PostgreSQL parser's range.
          instant := timestamptz '0001-01-01 00:00:00+00'
              + (left(w.review_order,10)::bigint-1440)*interval '1 minute'
              + (substring(w.review_order,11,2)||'.'||rpad(substring(w.review_order,13,6),6,'0'))::numeric*interval '1 second';
          -- The v1 timeline cursor uses a UTC DateTime with microsecond resolution.
          -- Keep the original offset, leap second and fraction separately for the response.
          instant:=greatest(timestamptz '0001-01-01 00:00:00.000001+00',
                            least(instant,timestamptz '9999-12-31 23:59:59.999999+00'));
          entry:=gen_random_uuid();
          INSERT INTO crm.timeline_entries(tenant_id,id,contact_id,inbox_id,entry_kind,source,type,occurred_at,summary,admitted_time)
            VALUES(t,entry,contact,i.id,'external_event',event_source,event_type,instant,convert_to('External event','UTF8'),w.occurred_at_text);
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,iss,sub,'event.attached',box,'External event attached',correlation);
          UPDATE integration.direct_event_projection_work SET state='attached',attach_token=NULL,attach_until=NULL
            WHERE (tenant_id,inbox_id)=(t,box) AND attach_until>clock_timestamp();
          IF NOT FOUND THEN RAISE EXCEPTION 'EVENT_REVIEW_UNAVAILABLE'; END IF;
          RETURN QUERY SELECT 'OK',entry;
        END $f$;
        """;

    protected override void Down(MigrationBuilder migration) => migration.Sql($$"""
        -- A committed attachment must retain its idempotent receipt and audit on downgrade.
        LOCK TABLE integration.direct_event_inbox,integration.direct_event_projection_work IN ACCESS EXCLUSIVE MODE;
        DO $f$
        DECLARE tenant uuid; prior text:=current_setting('crm.tenant_id',true);
        BEGIN
          FOR tenant IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',tenant::text,true);
            IF EXISTS (SELECT FROM integration.direct_event_projection_work WHERE tenant_id=tenant AND state='attached') THEN
              RAISE EXCEPTION 'DIRECT_ATTACHMENT_ROLLBACK_UNSAFE';
            END IF;
          END LOOP;
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true);
        END $f$;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}}));
        DROP FUNCTION platform.begin_direct_attachment(uuid,uuid,text,text),
            platform.finish_direct_attachment(uuid,uuid,uuid,bigint,text,text,text,uuid,bytea,text,text);
        ALTER TABLE crm.timeline_entries DROP COLUMN admitted_time;
        DROP TRIGGER clear_direct_attachment_lease ON integration.direct_event_projection_work;
        DROP FUNCTION integration.clear_direct_attachment_lease();
        ALTER TABLE integration.direct_event_projection_work DROP COLUMN attach_token,DROP COLUMN attach_until;
        """);
}
