using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201066000_DirectActionCatalog")]
public sealed class DirectActionCatalog : Migration
{
    private const string PriorActions = InitialChallengeDelivery.PriorActions +
        ",'installation.activated','installation.challenge_restarted','installation.disabled','installation.rotation_requested','installation.reapproval_requested','connection.created','connection.credential_reserved','connection.credential_published','connection.credential_failed','connection.credential_retry_required','connection.credential_revoked','connection.event_catalog_created','connection.activated','connection.disabled'";

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        CREATE TABLE integration.direct_action_catalog (
          tenant_id uuid NOT NULL,
          connection_id uuid NOT NULL,
          schema_version integer NOT NULL CHECK(schema_version BETWEEN 1 AND 999999999),
          method text NOT NULL CHECK(method IN ('GET','POST','PUT','PATCH','DELETE')),
          path text NOT NULL CHECK(length(path) BETWEEN 1 AND 2048 AND path ~ '^/[A-Za-z0-9._~/-]*$' AND path NOT LIKE '%//%' AND path !~ '(^|/)\.\.?(/|$)'),
          email_pointer text NOT NULL CHECK(length(email_pointer) BETWEEN 1 AND 1024 AND left(email_pointer,1)='/'),
          input_schema jsonb NOT NULL CHECK(jsonb_typeof(input_schema)='object'),
          output_schema jsonb NOT NULL CHECK(jsonb_typeof(output_schema)='object'),
          active boolean NOT NULL DEFAULT true,
          PRIMARY KEY(tenant_id,connection_id,schema_version),
          FOREIGN KEY(tenant_id,connection_id) REFERENCES integration.direct_connections(tenant_id,id)
        );
        ALTER TABLE integration.direct_action_catalog ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_catalog FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_action_catalog_tenant ON integration.direct_action_catalog
          USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        CREATE FUNCTION integration.guard_direct_action_catalog_immutability() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          IF TG_OP='DELETE' OR (NEW.tenant_id,NEW.connection_id,NEW.schema_version,NEW.method,NEW.path,NEW.email_pointer,NEW.input_schema,NEW.output_schema)
              IS DISTINCT FROM (OLD.tenant_id,OLD.connection_id,OLD.schema_version,OLD.method,OLD.path,OLD.email_pointer,OLD.input_schema,OLD.output_schema) THEN
            RAISE EXCEPTION 'DIRECT_ACTION_CATALOG_IMMUTABLE' USING ERRCODE='23514';
          END IF;
          RETURN NEW;
        END $f$;
        CREATE TRIGGER direct_action_catalog_immutable BEFORE UPDATE OR DELETE ON integration.direct_action_catalog
          FOR EACH ROW EXECUTE FUNCTION integration.guard_direct_action_catalog_immutability();
        REVOKE ALL ON FUNCTION integration.guard_direct_action_catalog_immutability() FROM PUBLIC;
        REVOKE ALL ON integration.direct_action_catalog FROM PUBLIC;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}},'connection.action_catalog_created'));
        CREATE FUNCTION platform.put_direct_action_catalog(t uuid,conn uuid,expected bigint,ver integer,verb text,relative_path text,ptr text,input_doc jsonb,output_doc jsonb,iss text,sub text,correlation text)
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
            OR correlation IS NULL OR length(correlation)=0 THEN RAISE EXCEPTION 'DIRECT_ACTION_CATALOG_INVALID' USING ERRCODE='22023'; END IF;
          INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema)
          VALUES(t,conn,ver,verb,relative_path,ptr,input_doc,output_doc) ON CONFLICT DO NOTHING;
          IF NOT FOUND THEN RETURN QUERY SELECT 'conflict'::text,NULL::bigint; RETURN; END IF;
          UPDATE integration.direct_connections d SET version=d.version+1 WHERE (d.tenant_id,d.id)=(t,conn) RETURNING d.version INTO current_version;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
          VALUES(gen_random_uuid(),t,iss,sub,'connection.action_catalog_created',conn,'Action catalog version created',correlation);
          RETURN QUERY SELECT 'created'::text,current_version;
        END $f$;
        CREATE FUNCTION platform.read_direct_action_catalog(t uuid,conn uuid,ver integer,iss text,sub text)
        RETURNS TABLE(method text,path text,schema_version integer,email_pointer text,input_schema jsonb,output_schema jsonb)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          RETURN QUERY SELECT a.method,a.path,a.schema_version,a.email_pointer,a.input_schema,a.output_schema
            FROM integration.direct_action_catalog a WHERE (a.tenant_id,a.connection_id,a.schema_version)=(t,conn,ver);
        END $f$;
        REVOKE ALL ON FUNCTION platform.put_direct_action_catalog(uuid,uuid,bigint,integer,text,text,text,jsonb,jsonb,text,text,text),
          platform.read_direct_action_catalog(uuid,uuid,integer,text,text) FROM PUBLIC;
        CREATE OR REPLACE FUNCTION platform.transition_direct_connection(t uuid,conn uuid,expected bigint,requested text,iss text,sub text,correlation text)
        RETURNS TABLE(status text,name text,base_url text,state text,version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE current_row integration.direct_connections%ROWTYPE;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          IF expected IS NULL OR expected<1 OR requested NOT IN ('active','disabled') OR correlation IS NULL OR length(correlation)=0 THEN
            RAISE EXCEPTION 'DIRECT_CONNECTION_TRANSITION_INVALID' USING ERRCODE='22023';
          END IF;
          SELECT * INTO current_row FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN; END IF;
          IF current_row.version<>expected THEN RETURN QUERY SELECT 'stale'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN; END IF;
          IF requested='disabled' THEN
            PERFORM pg_advisory_xact_lock(hashtextextended(t::text||':'||conn::text,429112));
          END IF;
          IF current_row.state=requested OR (requested='disabled' AND current_row.state<>'active') THEN
            RETURN QUERY SELECT 'conflict'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN;
          END IF;
          IF requested='active' AND (NOT ((EXISTS (SELECT FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.slot,b.status)=(t,conn,'inbound-hmac','active'))
                    AND EXISTS (SELECT FROM integration.direct_event_catalog e WHERE (e.tenant_id,e.connection_id,e.active)=(t,conn,true)))
                   OR (EXISTS (SELECT FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.slot,b.status)=(t,conn,'outbound-api-key','active'))
                    AND EXISTS (SELECT FROM integration.direct_action_catalog a WHERE (a.tenant_id,a.connection_id,a.active)=(t,conn,true))))
            OR EXISTS (SELECT FROM integration.direct_credential_operations o WHERE (o.tenant_id,o.connection_id)=(t,conn) AND o.state IN ('reserved','retry_required'))) THEN
            RETURN QUERY SELECT 'incomplete'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN;
          END IF;
          UPDATE integration.direct_connections d SET state=requested,version=d.version+1 WHERE (d.tenant_id,d.id)=(t,conn) RETURNING d.* INTO current_row;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,iss,sub,CASE requested WHEN 'active' THEN 'connection.activated' ELSE 'connection.disabled' END,conn,'Connection state changed',correlation);
          RETURN QUERY SELECT 'updated'::text,current_row.name,current_row.base_url,current_row.state,current_row.version;
        END $f$;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""

        LOCK TABLE integration.direct_connections IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_connections NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_connections WHERE state<>'draft') OR EXISTS (SELECT FROM audit.entries WHERE action IN ('connection.activated','connection.disabled')) THEN
            RAISE EXCEPTION 'DIRECT_CONNECTION_LIFECYCLE_ROLLBACK_UNSAFE';
          END IF;
        END $f$;
        ALTER TABLE integration.direct_connections FORCE ROW LEVEL SECURITY;
        CREATE OR REPLACE FUNCTION platform.transition_direct_connection(t uuid,conn uuid,expected bigint,requested text,iss text,sub text,correlation text)
        RETURNS TABLE(status text,name text,base_url text,state text,version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE current_row integration.direct_connections%ROWTYPE;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          IF expected IS NULL OR expected<1 OR requested NOT IN ('active','disabled') OR correlation IS NULL OR length(correlation)=0 THEN
            RAISE EXCEPTION 'DIRECT_CONNECTION_TRANSITION_INVALID' USING ERRCODE='22023';
          END IF;
          SELECT * INTO current_row FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN; END IF;
          IF current_row.version<>expected THEN RETURN QUERY SELECT 'stale'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN; END IF;
          IF requested='disabled' THEN
            PERFORM pg_advisory_xact_lock(hashtextextended(t::text||':'||conn::text,429112));
          END IF;
          IF current_row.state=requested OR (requested='disabled' AND current_row.state<>'active') THEN
            RETURN QUERY SELECT 'conflict'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN;
          END IF;
          IF requested='active' AND (NOT EXISTS (SELECT FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.slot,b.status)=(t,conn,'inbound-hmac','active'))
            OR NOT EXISTS (SELECT FROM integration.direct_event_catalog e WHERE (e.tenant_id,e.connection_id,e.active)=(t,conn,true))
            OR EXISTS (SELECT FROM integration.direct_credential_operations o WHERE (o.tenant_id,o.connection_id)=(t,conn) AND o.state IN ('reserved','retry_required'))) THEN
            RETURN QUERY SELECT 'incomplete'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN;
          END IF;
          UPDATE integration.direct_connections d SET state=requested,version=d.version+1 WHERE (d.tenant_id,d.id)=(t,conn) RETURNING d.* INTO current_row;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,iss,sub,CASE requested WHEN 'active' THEN 'connection.activated' ELSE 'connection.disabled' END,conn,'Connection state changed',correlation);
          RETURN QUERY SELECT 'updated'::text,current_row.name,current_row.base_url,current_row.state,current_row.version;
        END $f$;

        LOCK TABLE integration.direct_action_catalog IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_catalog NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_action_catalog) THEN RAISE EXCEPTION 'DIRECT_ACTION_CATALOG_ROLLBACK_UNSAFE'; END IF;
        END $f$;
        DROP FUNCTION platform.put_direct_action_catalog(uuid,uuid,bigint,integer,text,text,text,jsonb,jsonb,text,text,text),
          platform.read_direct_action_catalog(uuid,uuid,integer,text,text);
        DROP TABLE integration.direct_action_catalog;
        DROP FUNCTION integration.guard_direct_action_catalog_immutability();
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}}));
        """);
}
