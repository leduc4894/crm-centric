using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Platform.Infrastructure.Persistence.Migrations;
[DbContext(typeof(PlatformDbContext))]
[Migration("20261201087000_DirectActionReceiptFence")]
public sealed class DirectActionReceiptFence : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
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
          -- A duplicate may have committed while this transaction waited for the lifecycle lock.
          SELECT * INTO existing FROM integration.direct_action_outbox a WHERE (a.tenant_id,a.operation_id)=(t,operation);
          IF FOUND THEN
            IF (existing.connection_id,existing.connection_version,existing.catalog_version,existing.payload_hash,existing.contact_id,existing.contact_version) IS DISTINCT FROM (conn,expected,ver,hash,contact,contact_ver) THEN RETURN QUERY SELECT 'conflict'::text,NULL::uuid;
            ELSE RETURN QUERY SELECT 'duplicate'::text,existing.id; END IF; RETURN;
          END IF;
          IF destination.id IS NULL OR destination.state<>'active' OR destination.version<>expected THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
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
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_action_outbox) THEN RAISE EXCEPTION 'DIRECT_ACTION_RECEIPT_ROLLBACK_UNSAFE'; END IF;
        END $f$;
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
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
        """);
}
