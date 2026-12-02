using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201064000_DirectEventCatalogAccess")]
public sealed class DirectEventCatalogAccess : Migration
{
    private const string PriorActions = InitialChallengeDelivery.PriorActions +
        ",'installation.activated','installation.challenge_restarted','installation.disabled','installation.rotation_requested','installation.reapproval_requested','connection.created','connection.credential_reserved','connection.credential_published','connection.credential_failed','connection.credential_retry_required','connection.credential_revoked'";

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}},'connection.event_catalog_created'));
        CREATE FUNCTION platform.put_direct_event_catalog(t uuid,conn uuid,expected bigint,ver integer,src text,typ text,ptr text,schema_doc jsonb,iss text,sub text,correlation text)
        RETURNS TABLE(status text,new_version bigint) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE connection_state text; current_version bigint;
        BEGIN
            PERFORM integration.check_direct_connection_admin(t,iss,sub);
            SELECT d.state,d.version INTO connection_state,current_version FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
            IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::bigint; RETURN; END IF;
            IF expected IS NULL OR expected<1 THEN RAISE EXCEPTION 'DIRECT_EVENT_CATALOG_INVALID' USING ERRCODE='22023'; END IF;
            IF current_version<>expected THEN RETURN QUERY SELECT 'stale'::text,NULL::bigint; RETURN; END IF;
            IF connection_state='active' THEN RETURN QUERY SELECT 'conflict'::text,NULL::bigint; RETURN; END IF;
            IF ver NOT BETWEEN 1 AND 999999999 OR length(src) NOT BETWEEN 1 AND 2048 OR length(typ) NOT BETWEEN 1 AND 512
              OR length(ptr) NOT BETWEEN 1 AND 1024 OR left(ptr,1)<>'/' OR jsonb_typeof(schema_doc) IS DISTINCT FROM 'object'
              OR length(correlation)=0 THEN RAISE EXCEPTION 'DIRECT_EVENT_CATALOG_INVALID' USING ERRCODE='22023'; END IF;
            INSERT INTO integration.direct_event_catalog(tenant_id,connection_id,schema_version,source,event_type,email_pointer,data_schema)
            VALUES(t,conn,ver,src,typ,ptr,schema_doc) ON CONFLICT DO NOTHING;
            IF NOT FOUND THEN RETURN QUERY SELECT 'conflict'::text,NULL::bigint; RETURN; END IF;
            UPDATE integration.direct_connections d SET version=d.version+1 WHERE (d.tenant_id,d.id)=(t,conn) RETURNING d.version INTO current_version;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,iss,sub,'connection.event_catalog_created',conn,'Event catalog version created',correlation);
            RETURN QUERY SELECT 'created'::text,current_version;
        END $f$;
        CREATE FUNCTION platform.read_direct_event_catalog(t uuid,conn uuid,ver integer,iss text,sub text)
        RETURNS TABLE(source text,event_type text,schema_version integer,email_pointer text,data_schema jsonb)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            PERFORM integration.check_direct_connection_admin(t,iss,sub);
            RETURN QUERY SELECT c.source,c.event_type,c.schema_version,c.email_pointer,c.data_schema
                FROM integration.direct_event_catalog c WHERE (c.tenant_id,c.connection_id,c.schema_version)=(t,conn,ver);
        END $f$;
        REVOKE ALL ON FUNCTION platform.put_direct_event_catalog(uuid,uuid,bigint,integer,text,text,text,jsonb,text,text,text),
          platform.read_direct_event_catalog(uuid,uuid,integer,text,text) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM audit.entries WHERE action='connection.event_catalog_created') THEN
            RAISE EXCEPTION 'DIRECT_EVENT_CATALOG_ROLLBACK_UNSAFE';
          END IF;
        END $f$;
        DROP FUNCTION platform.put_direct_event_catalog(uuid,uuid,bigint,integer,text,text,text,jsonb,text,text,text),
          platform.read_direct_event_catalog(uuid,uuid,integer,text,text);
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}}));
        """);
}
