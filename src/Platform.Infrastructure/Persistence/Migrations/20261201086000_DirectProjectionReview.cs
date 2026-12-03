using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201086000_DirectProjectionReview")]
public sealed class DirectProjectionReview : Migration
{
    protected override void Up(MigrationBuilder migration) => migration.Sql("""
        ALTER TABLE integration.direct_event_projection_work
          ADD COLUMN occurred_at_text text CHECK(occurred_at_text ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}([.][0-9]+)?([Zz]|[+-][0-9]{2}:[0-9]{2})$'),
          ADD COLUMN ciphertext_digest bytea CHECK(octet_length(ciphertext_digest)=32),
          ADD COLUMN candidate_id uuid,
          ADD COLUMN candidate_version bigint,
          ADD COLUMN review_reason text CHECK(review_reason IN ('EMAIL_INVALID','CONTACT_UNKNOWN','CANDIDATE_FOUND')),
          ADD CHECK ((candidate_id IS NULL)=(candidate_version IS NULL));
        CREATE FUNCTION platform.claim_direct_projection(t uuid,worker text,seconds integer)
        RETURNS TABLE(inbox_id uuid,lease_token uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          IF seconds IS NULL OR seconds NOT BETWEEN 1 AND 300 OR worker IS NULL OR length(worker) NOT BETWEEN 1 AND 128 THEN
            RAISE EXCEPTION 'DIRECT_LEASE_ARGUMENT_INVALID' USING ERRCODE='22023';
          END IF;
          RETURN QUERY WITH next AS (
            SELECT p.inbox_id FROM integration.direct_event_projection_work p WHERE p.tenant_id=t
              AND (p.state='pending' OR (p.state='leased' AND p.lease_until<=clock_timestamp()))
              ORDER BY p.inbox_id LIMIT 1 FOR UPDATE SKIP LOCKED
          )
          UPDATE integration.direct_event_projection_work p SET state='leased',lease_token=gen_random_uuid(),
            lease_until=clock_timestamp()+make_interval(secs=>seconds)
            FROM next WHERE p.tenant_id=t AND p.inbox_id=next.inbox_id RETURNING p.inbox_id,p.lease_token;
        END $f$;
        CREATE FUNCTION platform.read_direct_projection(t uuid,box uuid,token uuid)
        RETURNS TABLE(connection_id uuid,ciphertext text,source text,event_type text,email_pointer text,body_hash bytea)
        LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS $f$
          SELECT i.connection_id,i.ciphertext,c.source,c.event_type,c.email_pointer,i.body_hash
          FROM integration.direct_event_projection_work p
          JOIN integration.direct_event_inbox i ON (i.tenant_id,i.id)=(p.tenant_id,p.inbox_id)
          JOIN integration.direct_event_catalog c ON (c.tenant_id,c.connection_id,c.schema_version)=(i.tenant_id,i.connection_id,i.schema_version)
          WHERE t=nullif(current_setting('crm.tenant_id',true),'')::uuid AND (p.tenant_id,p.inbox_id)=(t,box)
            AND p.state='leased' AND p.lease_token=token AND p.lease_until>clock_timestamp() AND i.ciphertext IS NOT NULL
        $f$;
        CREATE FUNCTION platform.publish_direct_projection(t uuid,box uuid,token uuid,digest bytea,event_time text,email text)
        RETURNS TABLE(reason text,contact_id uuid,contact_version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE candidate uuid; ver bigint; outcome text;
        BEGIN
          IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          PERFORM FROM integration.direct_event_inbox i WHERE (i.tenant_id,i.id)=(t,box)
            AND sha256(convert_to(i.ciphertext,'UTF8'))=digest FOR SHARE;
          IF NOT FOUND THEN RETURN; END IF;
          PERFORM FROM integration.direct_event_projection_work p WHERE (p.tenant_id,p.inbox_id)=(t,box)
            AND p.state='leased' AND p.lease_token=token FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT c.id,c.version INTO candidate,ver FROM crm.contacts c WHERE c.tenant_id=t AND c.deleted_at IS NULL
            AND c.email_normalized=lower(btrim(publish_direct_projection.email));
          outcome:=CASE WHEN email IS NULL THEN 'EMAIL_INVALID' WHEN candidate IS NULL THEN 'CONTACT_UNKNOWN' ELSE 'CANDIDATE_FOUND' END;
          UPDATE integration.direct_event_projection_work p SET state='review',lease_token=NULL,lease_until=NULL,
            ciphertext_digest=digest,occurred_at_text=event_time,candidate_id=candidate,candidate_version=ver,review_reason=outcome
            WHERE (p.tenant_id,p.inbox_id)=(t,box) AND p.lease_until>clock_timestamp();
          IF FOUND THEN RETURN QUERY SELECT outcome,candidate,ver; END IF;
        END $f$;
        REVOKE ALL ON FUNCTION platform.claim_direct_projection(uuid,text,integer), platform.read_direct_projection(uuid,uuid,uuid),
          platform.publish_direct_projection(uuid,uuid,uuid,bytea,text,text) FROM PUBLIC;
        CREATE FUNCTION integration.invalidate_rotated_projection() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          UPDATE integration.direct_event_projection_work SET state='pending',lease_token=NULL,lease_until=NULL,
            ciphertext_digest=NULL,occurred_at_text=NULL,candidate_id=NULL,candidate_version=NULL,review_reason=NULL
            WHERE (tenant_id,inbox_id)=(NEW.tenant_id,NEW.id) AND state IN ('leased','review');
          RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION integration.invalidate_rotated_projection() FROM PUBLIC;
        CREATE TRIGGER invalidate_rotated_projection AFTER UPDATE OF ciphertext ON integration.direct_event_inbox FOR EACH ROW
          WHEN (NEW.ciphertext IS NOT NULL AND OLD.ciphertext IS DISTINCT FROM NEW.ciphertext)
          EXECUTE FUNCTION integration.invalidate_rotated_projection();
        """);

    protected override void Down(MigrationBuilder migration) => migration.Sql("""
        LOCK TABLE integration.direct_event_inbox,integration.direct_event_projection_work IN ACCESS EXCLUSIVE MODE;
        DO $f$
        DECLARE t uuid; prior text:=current_setting('crm.tenant_id',true);
        BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t::text,true);
            IF EXISTS (SELECT FROM integration.direct_event_projection_work WHERE tenant_id=t AND state IN ('leased','review','attached')) THEN
              RAISE EXCEPTION 'DIRECT_PROJECTION_ROLLBACK_UNSAFE';
            END IF;
          END LOOP;
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true);
        END $f$;
        DROP TRIGGER invalidate_rotated_projection ON integration.direct_event_inbox;
        DROP FUNCTION integration.invalidate_rotated_projection(),platform.claim_direct_projection(uuid,text,integer),
          platform.read_direct_projection(uuid,uuid,uuid),platform.publish_direct_projection(uuid,uuid,uuid,bytea,text,text);
        ALTER TABLE integration.direct_event_projection_work DROP COLUMN occurred_at_text,DROP COLUMN ciphertext_digest,
          DROP COLUMN candidate_id,DROP COLUMN candidate_version,DROP COLUMN review_reason;
        """);
}
