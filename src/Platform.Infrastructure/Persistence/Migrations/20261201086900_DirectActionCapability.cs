using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201086900_DirectActionCapability")]
public sealed class DirectActionCapability : Migration
{
    protected override void Up(MigrationBuilder migrations)
    {
        migrations.Sql("""
        ALTER TABLE integration.direct_action_catalog
          ADD COLUMN delivery_guarantee text NOT NULL DEFAULT 'unverified' CHECK(delivery_guarantee IN ('unverified','receiver_idempotent')),
          ADD COLUMN completion_guarantee text NOT NULL DEFAULT 'unverified' CHECK(completion_guarantee IN ('unverified','synchronous_effect')),
          ADD COLUMN dedup_retention_seconds integer,
          ADD CONSTRAINT direct_action_capability_valid CHECK((delivery_guarantee='unverified' AND dedup_retention_seconds IS NULL) OR (delivery_guarantee='receiver_idempotent' AND dedup_retention_seconds IS NOT NULL AND dedup_retention_seconds BETWEEN 86400 AND 31536000));
        ALTER TABLE integration.direct_action_outbox ADD CONSTRAINT direct_action_dedup_retention_required CHECK(delivery_guarantee<>'receiver_idempotent' OR dedup_retention_seconds IS NOT NULL);
        CREATE OR REPLACE FUNCTION integration.guard_direct_action_catalog_immutability() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          IF TG_OP='DELETE' OR (NEW.tenant_id,NEW.connection_id,NEW.schema_version,NEW.method,NEW.path,NEW.email_pointer,NEW.input_schema,NEW.output_schema,NEW.delivery_guarantee,NEW.completion_guarantee,NEW.dedup_retention_seconds)
              IS DISTINCT FROM (OLD.tenant_id,OLD.connection_id,OLD.schema_version,OLD.method,OLD.path,OLD.email_pointer,OLD.input_schema,OLD.output_schema,OLD.delivery_guarantee,OLD.completion_guarantee,OLD.dedup_retention_seconds) THEN
            RAISE EXCEPTION 'DIRECT_ACTION_CATALOG_IMMUTABLE' USING ERRCODE='23514';
          END IF; RETURN NEW;
        END $f$;
        CREATE FUNCTION platform.put_direct_action_catalog_v2(t uuid,conn uuid,expected bigint,ver integer,verb text,relative_path text,ptr text,input_doc jsonb,output_doc jsonb,delivery text,completion text,retention integer,iss text,sub text,correlation text)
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
            OR delivery NOT IN ('unverified','receiver_idempotent') OR completion NOT IN ('unverified','synchronous_effect')
            OR (delivery='receiver_idempotent' AND (retention IS NULL OR retention NOT BETWEEN 86400 AND 31536000))
            OR (delivery='unverified' AND retention IS NOT NULL) OR correlation IS NULL OR length(correlation)=0 THEN RAISE EXCEPTION 'DIRECT_ACTION_CATALOG_INVALID' USING ERRCODE='22023'; END IF;
          INSERT INTO integration.direct_action_catalog(tenant_id,connection_id,schema_version,method,path,email_pointer,input_schema,output_schema,delivery_guarantee,completion_guarantee,dedup_retention_seconds)
          VALUES(t,conn,ver,verb,relative_path,ptr,input_doc,output_doc,delivery,completion,retention) ON CONFLICT DO NOTHING;
          IF NOT FOUND THEN RETURN QUERY SELECT 'conflict'::text,NULL::bigint; RETURN; END IF;
          UPDATE integration.direct_connections d SET version=d.version+1 WHERE (d.tenant_id,d.id)=(t,conn) RETURNING d.version INTO current_version;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
          VALUES(gen_random_uuid(),t,iss,sub,'connection.action_catalog_created',conn,'Action catalog version created',correlation);
          RETURN QUERY SELECT 'created'::text,current_version;
        END $f$;
        CREATE FUNCTION platform.read_direct_action_catalog_v2(t uuid,conn uuid,ver integer,iss text,sub text)
        RETURNS TABLE(method text,path text,schema_version integer,email_pointer text,input_schema jsonb,output_schema jsonb,delivery_guarantee text,completion_guarantee text,dedup_retention_seconds integer)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          RETURN QUERY SELECT a.method,a.path,a.schema_version,a.email_pointer,a.input_schema,a.output_schema,a.delivery_guarantee,a.completion_guarantee,a.dedup_retention_seconds
            FROM integration.direct_action_catalog a WHERE (a.tenant_id,a.connection_id,a.schema_version)=(t,conn,ver);
        END $f$;
        REVOKE ALL ON FUNCTION platform.put_direct_action_catalog_v2(uuid,uuid,bigint,integer,text,text,text,jsonb,jsonb,text,text,integer,text,text,text),platform.read_direct_action_catalog_v2(uuid,uuid,integer,text,text) FROM PUBLIC;
        """);
        migrations.Sql(EnqueueV2);
    }
    protected override void Down(MigrationBuilder migrations)
    {
        migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox, integration.direct_action_catalog IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_catalog NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_action_outbox) OR EXISTS (SELECT FROM integration.direct_action_catalog WHERE delivery_guarantee<>'unverified' OR completion_guarantee<>'unverified') THEN
            RAISE EXCEPTION 'DIRECT_ACTION_CAPABILITY_ROLLBACK_UNSAFE';
          END IF;
        END $f$;
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_catalog FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_outbox DROP CONSTRAINT direct_action_dedup_retention_required;
        DROP FUNCTION platform.put_direct_action_catalog_v2(uuid,uuid,bigint,integer,text,text,text,jsonb,jsonb,text,text,integer,text,text,text),platform.read_direct_action_catalog_v2(uuid,uuid,integer,text,text);
        CREATE OR REPLACE FUNCTION integration.guard_direct_action_catalog_immutability() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          IF TG_OP='DELETE' OR (NEW.tenant_id,NEW.connection_id,NEW.schema_version,NEW.method,NEW.path,NEW.email_pointer,NEW.input_schema,NEW.output_schema)
              IS DISTINCT FROM (OLD.tenant_id,OLD.connection_id,OLD.schema_version,OLD.method,OLD.path,OLD.email_pointer,OLD.input_schema,OLD.output_schema) THEN
            RAISE EXCEPTION 'DIRECT_ACTION_CATALOG_IMMUTABLE' USING ERRCODE='23514';
          END IF; RETURN NEW;
        END $f$;
        """);
        migrations.Sql(EnqueueV1);
        migrations.Sql("ALTER TABLE integration.direct_action_catalog DROP CONSTRAINT direct_action_capability_valid, DROP COLUMN dedup_retention_seconds, DROP COLUMN completion_guarantee, DROP COLUMN delivery_guarantee");
    }
    private const string EnqueueV1 = """
        CREATE OR REPLACE FUNCTION platform.enqueue_direct_action(t uuid, conn uuid, expected bigint, ver integer, operation uuid, action uuid, hash bytea, cipher text, contact uuid DEFAULT NULL, contact_ver bigint DEFAULT NULL)
        RETURNS TABLE(status text,action_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE existing integration.direct_action_outbox%ROWTYPE;
                destination integration.direct_connections%ROWTYPE;
                catalog integration.direct_action_catalog%ROWTYPE;
                credential integration.direct_credential_bindings%ROWTYPE;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN
            RAISE EXCEPTION 'DIRECT_ACTION_ISOLATION_UNSUPPORTED' USING ERRCODE='25001';
          END IF;
          IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          IF conn IS NULL OR expected IS NULL OR expected<1 OR ver IS NULL OR ver<1 OR operation IS NULL OR action IS NULL OR octet_length(hash) IS DISTINCT FROM 32 OR ((contact IS NULL) <> (contact_ver IS NULL)) OR (contact_ver IS NOT NULL AND contact_ver<1) OR cipher IS NULL OR length(cipher)>524288 OR cipher !~ '^vault:v[0-9]+:[A-Za-z0-9+/=]+$' THEN
            RAISE EXCEPTION 'DIRECT_ACTION_ARGUMENT_INVALID' USING ERRCODE='22023';
          END IF;
          SELECT * INTO existing FROM integration.direct_action_outbox a WHERE (a.tenant_id,a.operation_id)=(t,operation);
          IF FOUND THEN
            IF (existing.connection_id,existing.connection_version,existing.catalog_version,existing.payload_hash,existing.contact_id,existing.contact_version) IS DISTINCT FROM (conn,expected,ver,hash,contact,contact_ver) THEN RETURN QUERY SELECT 'conflict'::text,NULL::uuid;
            ELSE RETURN QUERY SELECT 'duplicate'::text,existing.id; END IF; RETURN;
          END IF;
          SELECT * INTO destination FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          IF NOT FOUND OR destination.state<>'active' OR destination.version<>expected THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          SELECT * INTO catalog FROM integration.direct_action_catalog a WHERE (a.tenant_id,a.connection_id,a.schema_version,a.active)=(t,conn,ver,true) FOR SHARE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          IF contact IS NOT NULL THEN
            PERFORM 1 FROM crm.contacts c WHERE (c.tenant_id,c.id,c.version)=(t,contact,contact_ver) AND c.deleted_at IS NULL FOR SHARE;
            IF NOT FOUND THEN RETURN QUERY SELECT 'contact_stale'::text,NULL::uuid; RETURN; END IF;
          END IF;
          SELECT * INTO credential FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.slot,b.status)=(t,conn,'outbound-api-key','active') FOR SHARE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          INSERT INTO integration.direct_action_outbox(tenant_id,id,operation_id,connection_id,connection_version,catalog_version,origin,method,path,input_schema,output_schema,delivery_guarantee,completion_guarantee,payload_hash,ciphertext,credential_reference,credential_version,contact_id,contact_version)
          VALUES(t,action,operation,conn,expected,ver,destination.base_url,catalog.method,catalog.path,catalog.input_schema,catalog.output_schema,'unverified','unverified',hash,cipher,credential.reference_id,credential.version,contact,contact_ver)
          ON CONFLICT (tenant_id,operation_id) DO NOTHING;
          IF FOUND THEN RETURN QUERY SELECT 'created'::text,action; RETURN; END IF;
          SELECT * INTO existing FROM integration.direct_action_outbox a WHERE (a.tenant_id,a.operation_id)=(t,operation);
          IF NOT FOUND THEN RAISE EXCEPTION 'DIRECT_ACTION_RETRY_REQUIRED' USING ERRCODE='40001'; END IF;
          IF (existing.connection_id,existing.connection_version,existing.catalog_version,existing.payload_hash,existing.contact_id,existing.contact_version) IS DISTINCT FROM (conn,expected,ver,hash,contact,contact_ver) THEN RETURN QUERY SELECT 'conflict'::text,NULL::uuid;
          ELSE RETURN QUERY SELECT 'duplicate'::text,existing.id; END IF;
        END $f$;
        """;
    private const string EnqueueV2 = """
        CREATE OR REPLACE FUNCTION platform.enqueue_direct_action(t uuid, conn uuid, expected bigint, ver integer, operation uuid, action uuid, hash bytea, cipher text, contact uuid DEFAULT NULL, contact_ver bigint DEFAULT NULL)
        RETURNS TABLE(status text,action_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE existing integration.direct_action_outbox%ROWTYPE;
                destination integration.direct_connections%ROWTYPE;
                catalog integration.direct_action_catalog%ROWTYPE;
                credential integration.direct_credential_bindings%ROWTYPE;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN
            RAISE EXCEPTION 'DIRECT_ACTION_ISOLATION_UNSUPPORTED' USING ERRCODE='25001';
          END IF;
          IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          IF conn IS NULL OR expected IS NULL OR expected<1 OR ver IS NULL OR ver<1 OR operation IS NULL OR action IS NULL OR octet_length(hash) IS DISTINCT FROM 32 OR ((contact IS NULL) <> (contact_ver IS NULL)) OR (contact_ver IS NOT NULL AND contact_ver<1) OR cipher IS NULL OR length(cipher)>524288 OR cipher !~ '^vault:v[0-9]+:[A-Za-z0-9+/=]+$' THEN
            RAISE EXCEPTION 'DIRECT_ACTION_ARGUMENT_INVALID' USING ERRCODE='22023';
          END IF;
          SELECT * INTO existing FROM integration.direct_action_outbox a WHERE (a.tenant_id,a.operation_id)=(t,operation);
          IF FOUND THEN
            IF (existing.connection_id,existing.connection_version,existing.catalog_version,existing.payload_hash,existing.contact_id,existing.contact_version) IS DISTINCT FROM (conn,expected,ver,hash,contact,contact_ver) THEN RETURN QUERY SELECT 'conflict'::text,NULL::uuid;
            ELSE RETURN QUERY SELECT 'duplicate'::text,existing.id; END IF; RETURN;
          END IF;
          SELECT * INTO destination FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          IF NOT FOUND OR destination.state<>'active' OR destination.version<>expected THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          SELECT * INTO catalog FROM integration.direct_action_catalog a WHERE (a.tenant_id,a.connection_id,a.schema_version,a.active)=(t,conn,ver,true) FOR SHARE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          IF contact IS NOT NULL THEN
            PERFORM 1 FROM crm.contacts c WHERE (c.tenant_id,c.id,c.version)=(t,contact,contact_ver) AND c.deleted_at IS NULL FOR SHARE;
            IF NOT FOUND THEN RETURN QUERY SELECT 'contact_stale'::text,NULL::uuid; RETURN; END IF;
          END IF;
          SELECT * INTO credential FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.slot,b.status)=(t,conn,'outbound-api-key','active') FOR SHARE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          INSERT INTO integration.direct_action_outbox(tenant_id,id,operation_id,connection_id,connection_version,catalog_version,origin,method,path,input_schema,output_schema,delivery_guarantee,completion_guarantee,dedup_retention_seconds,payload_hash,ciphertext,credential_reference,credential_version,contact_id,contact_version)
          VALUES(t,action,operation,conn,expected,ver,destination.base_url,catalog.method,catalog.path,catalog.input_schema,catalog.output_schema,catalog.delivery_guarantee,catalog.completion_guarantee,catalog.dedup_retention_seconds,hash,cipher,credential.reference_id,credential.version,contact,contact_ver)
          ON CONFLICT (tenant_id,operation_id) DO NOTHING;
          IF FOUND THEN RETURN QUERY SELECT 'created'::text,action; RETURN; END IF;
          SELECT * INTO existing FROM integration.direct_action_outbox a WHERE (a.tenant_id,a.operation_id)=(t,operation);
          IF NOT FOUND THEN RAISE EXCEPTION 'DIRECT_ACTION_RETRY_REQUIRED' USING ERRCODE='40001'; END IF;
          IF (existing.connection_id,existing.connection_version,existing.catalog_version,existing.payload_hash,existing.contact_id,existing.contact_version) IS DISTINCT FROM (conn,expected,ver,hash,contact,contact_ver) THEN RETURN QUERY SELECT 'conflict'::text,NULL::uuid;
          ELSE RETURN QUERY SELECT 'duplicate'::text,existing.id; END IF;
        END $f$;
        """;
}
