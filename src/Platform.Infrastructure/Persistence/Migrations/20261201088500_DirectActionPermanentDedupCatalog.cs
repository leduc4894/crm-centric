using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Platform.Infrastructure.Persistence.Migrations;
[DbContext(typeof(PlatformDbContext))]
[Migration("20261201088500_DirectActionPermanentDedupCatalog")]
public sealed class DirectActionPermanentDedupCatalog : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        ALTER TABLE integration.direct_action_catalog ADD COLUMN permanent_dedup_v1 boolean NOT NULL DEFAULT false;
        CREATE FUNCTION integration.guard_permanent_dedup_catalog() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          IF NEW.permanent_dedup_v1 IS DISTINCT FROM OLD.permanent_dedup_v1 THEN RAISE EXCEPTION 'DIRECT_ACTION_CATALOG_IMMUTABLE' USING ERRCODE='23514'; END IF;
          RETURN NEW;
        END $f$;
        CREATE TRIGGER guard_permanent_dedup_catalog BEFORE UPDATE ON integration.direct_action_catalog FOR EACH ROW EXECUTE FUNCTION integration.guard_permanent_dedup_catalog();
        REVOKE ALL ON FUNCTION integration.guard_permanent_dedup_catalog() FROM PUBLIC;
        CREATE FUNCTION integration.fence_permanent_dedup_until_ready() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF EXISTS(SELECT FROM integration.direct_action_catalog c WHERE (c.tenant_id,c.connection_id,c.schema_version)=(NEW.tenant_id,NEW.connection_id,NEW.catalog_version) AND c.permanent_dedup_v1) THEN
            RAISE EXCEPTION 'DIRECT_ACTION_PERMANENT_NOT_READY' USING ERRCODE='55000';
          END IF;
          RETURN NEW;
        END $f$;
        CREATE TRIGGER fence_permanent_dedup_until_ready BEFORE INSERT ON integration.direct_action_outbox FOR EACH ROW EXECUTE FUNCTION integration.fence_permanent_dedup_until_ready();
        REVOKE ALL ON FUNCTION integration.fence_permanent_dedup_until_ready() FROM PUBLIC;

        CREATE FUNCTION platform.put_direct_action_catalog_v3(t uuid,conn uuid,expected bigint,ver integer,verb text,relative_path text,ptr text,input_doc jsonb,output_doc jsonb,delivery text,completion text,retention integer,iss text,sub text,correlation text)
        RETURNS TABLE(status text,new_version bigint) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE connection_state text; current_version bigint;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          SELECT d.state,d.version INTO connection_state,current_version FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::bigint; RETURN; END IF;
          IF expected IS NULL OR expected<1 THEN RAISE EXCEPTION 'DIRECT_ACTION_CATALOG_INVALID' USING ERRCODE='22023'; END IF;
          IF current_version<>expected THEN RETURN QUERY SELECT 'stale'::text,NULL::bigint; RETURN; END IF;
          IF connection_state='active' THEN RETURN QUERY SELECT 'conflict'::text,NULL::bigint; RETURN; END IF;
          IF ver NOT BETWEEN 1 AND 999999999 OR verb NOT IN ('GET','POST','PUT','PATCH','DELETE')
            OR relative_path !~ '^/[A-Za-z0-9._~/-]*$' OR relative_path LIKE '%//%' OR relative_path ~ '(^|/)\.\.?(/|$)'
            OR length(relative_path)>2048 OR length(ptr) NOT BETWEEN 1 AND 1024 OR left(ptr,1)<>'/'
            OR jsonb_typeof(input_doc) IS DISTINCT FROM 'object' OR jsonb_typeof(output_doc) IS DISTINCT FROM 'object'
            OR delivery <> 'unverified' OR completion NOT IN ('unverified','synchronous_effect')
            OR (delivery='receiver_idempotent' AND (retention IS NULL OR retention NOT BETWEEN 86400 AND 31536000))
            OR (delivery='unverified' AND retention IS NOT NULL) OR correlation IS NULL OR length(correlation)=0 THEN RAISE EXCEPTION 'DIRECT_ACTION_CATALOG_INVALID' USING ERRCODE='22023'; END IF;
          INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,delivery_guarantee,completion_guarantee,dedup_retention_seconds,permanent_dedup_v1)
          VALUES(t,conn,ver,verb,relative_path,ptr,input_doc,output_doc,delivery,completion,retention,true) ON CONFLICT DO NOTHING;
          IF NOT FOUND THEN RETURN QUERY SELECT 'conflict'::text,NULL::bigint; RETURN; END IF;
          UPDATE integration.direct_connections d SET version=d.version+1 WHERE (d.tenant_id,d.id)=(t,conn) RETURNING d.version INTO current_version;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
          VALUES(gen_random_uuid(),t,iss,sub,'connection.action_catalog_created',conn,'Action catalog version created',correlation);
          RETURN QUERY SELECT 'created'::text,current_version;
        END $f$;
        CREATE FUNCTION platform.read_direct_action_catalog_v3(t uuid,conn uuid,ver integer,iss text,sub text)
        RETURNS TABLE(method text,path text,schema_version integer,email_pointer text,input_schema jsonb,output_schema jsonb,delivery_guarantee text,completion_guarantee text,dedup_retention_seconds integer)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          RETURN QUERY SELECT a.method,a.path,a.schema_version,a.email_pointer,a.input_schema,a.output_schema,a.delivery_guarantee,a.completion_guarantee,a.dedup_retention_seconds
            FROM integration.direct_action_catalog a WHERE (a.tenant_id,a.connection_id,a.schema_version)=(t,conn,ver) AND a.permanent_dedup_v1;
        END $f$;
        REVOKE ALL ON FUNCTION platform.put_direct_action_catalog_v3(uuid,uuid,bigint,integer,text,text,text,jsonb,jsonb,text,text,integer,text,text,text),platform.read_direct_action_catalog_v3(uuid,uuid,integer,text,text) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DO $f$ BEGIN RAISE EXCEPTION 'DIRECT_ACTION_PERMANENT_CATALOG_ROLLBACK_UNSAFE'; END $f$;
        """);
}
