using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201086200_DirectEventReviewList")]
public sealed class DirectEventReviewList : Migration
{
    protected override void Up(MigrationBuilder migration) => migration.Sql("""
        ALTER TABLE integration.direct_event_projection_work ADD COLUMN review_order text COLLATE "C";

        -- An immutable inbox time yields a persistent cursor anchor even after rotation or attach.
        -- Normalize to UTC minutes, then second (including 60), then an unrounded decimal fraction.
        CREATE FUNCTION integration.record_review_order() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE ts text:=NEW.occurred_at_text; zone text; offset_minutes integer:=0; minutes bigint;
        BEGIN
          IF ts IS NULL THEN RETURN NEW; END IF;
          zone:=substring(ts FROM '[+-][0-9]{2}:[0-9]{2}$');
          IF zone IS NOT NULL THEN
            offset_minutes:=(substring(zone,2,2)::integer*60+right(zone,2)::integer)
              * CASE left(zone,1) WHEN '-' THEN -1 ELSE 1 END;
          END IF;
          minutes:=((make_date(left(ts,4)::integer,substring(ts,6,2)::integer,substring(ts,9,2)::integer)
                    - date '0001-01-01')::bigint+1)*1440
                    +substring(ts,12,2)::integer*60+substring(ts,15,2)::integer-offset_minutes;
          NEW.review_order:=lpad(minutes::text,10,'0')||substring(ts,18,2)
            ||rtrim(coalesce(substring(ts FROM '[.]([0-9]+)'),''),'0');
          RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION integration.record_review_order() FROM PUBLIC;
        CREATE TRIGGER record_review_order BEFORE UPDATE OF occurred_at_text ON integration.direct_event_projection_work
          FOR EACH ROW EXECUTE FUNCTION integration.record_review_order();
        DO $f$
        DECLARE t uuid; prior text:=current_setting('crm.tenant_id',true);
        BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t::text,true);
            UPDATE integration.direct_event_projection_work SET occurred_at_text=occurred_at_text
              WHERE tenant_id=t AND occurred_at_text IS NOT NULL;
          END LOOP;
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true);
        END $f$;

        CREATE FUNCTION platform.list_direct_event_reviews(t uuid,anchor uuid,page_size integer,iss text,sub text)
        RETURNS TABLE(inbox_id uuid,connection_id uuid,source text,event_type text,occurred_at_text text,
                      candidate_id uuid,candidate_version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE bound text;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          IF page_size IS NULL OR page_size NOT BETWEEN 1 AND 101 THEN RAISE invalid_parameter_value; END IF;
          SELECT p.review_order INTO bound FROM integration.direct_event_projection_work p
            WHERE (p.tenant_id,p.inbox_id)=(t,anchor);
          RETURN QUERY SELECT p.inbox_id,i.connection_id,c.source,c.event_type,p.occurred_at_text,p.candidate_id,p.candidate_version
            FROM integration.direct_event_projection_work p
            JOIN integration.direct_event_inbox i ON (i.tenant_id,i.id)=(p.tenant_id,p.inbox_id)
            JOIN integration.direct_event_catalog c ON (c.tenant_id,c.connection_id,c.schema_version)=(t,i.connection_id,i.schema_version)
            WHERE p.tenant_id=t AND p.state='review' AND p.review_order IS NOT NULL
              AND (anchor IS NULL OR (p.review_order,p.inbox_id)<(bound,anchor))
            ORDER BY p.review_order DESC,p.inbox_id DESC LIMIT page_size;
        END $f$;
        REVOKE ALL ON FUNCTION platform.list_direct_event_reviews(uuid,uuid,integer,text,text) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migration) => migration.Sql("""
        LOCK TABLE integration.direct_event_inbox,integration.direct_event_projection_work IN ACCESS EXCLUSIVE MODE;
        DROP FUNCTION platform.list_direct_event_reviews(uuid,uuid,integer,text,text);
        DROP TRIGGER record_review_order ON integration.direct_event_projection_work;
        DROP FUNCTION integration.record_review_order();
        ALTER TABLE integration.direct_event_projection_work DROP COLUMN review_order;
        """);
}
