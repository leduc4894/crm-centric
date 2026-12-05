using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201071000_DirectInboxSnapshot")]
public sealed class DirectInboxSnapshot : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE TABLE integration.direct_event_subscription_revision (
          tenant_id uuid NOT NULL, connection_id uuid NOT NULL,
          revision bigint NOT NULL CHECK(revision > 0),
          PRIMARY KEY(tenant_id,connection_id),
          FOREIGN KEY(tenant_id,connection_id) REFERENCES integration.direct_connections(tenant_id,id)
        );
        CREATE TABLE integration.direct_event_subscriptions (
          tenant_id uuid NOT NULL, connection_id uuid NOT NULL,
          schema_version integer NOT NULL, workflow_id uuid NOT NULL,
          workflow_version integer NOT NULL CHECK(workflow_version > 0),
          PRIMARY KEY(tenant_id,connection_id,schema_version,workflow_id,workflow_version),
          FOREIGN KEY(tenant_id,connection_id) REFERENCES integration.direct_event_subscription_revision(tenant_id,connection_id),
          FOREIGN KEY(tenant_id,connection_id,schema_version) REFERENCES integration.direct_event_catalog(tenant_id,connection_id,schema_version)
        );
        ALTER TABLE integration.direct_event_subscription_revision ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_event_subscription_revision FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_event_subscription_revision_tenant ON integration.direct_event_subscription_revision
          USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        ALTER TABLE integration.direct_event_subscriptions ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_event_subscriptions FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_event_subscriptions_tenant ON integration.direct_event_subscriptions
          USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        ALTER TABLE integration.direct_event_inbox ADD COLUMN delivery_status text NOT NULL DEFAULT 'pending'
          CHECK(delivery_status IN ('pending','no_subscription','completed'));
        REVOKE ALL ON integration.direct_event_subscription_revision,integration.direct_event_subscriptions FROM PUBLIC;

        -- Owner-only building block: caller must already validate signed bytes, identity,
        -- pinned schema and ciphertext binding; this function does not grant admission authority.
        CREATE FUNCTION integration.admit_direct_inbox(t uuid,conn uuid,reference uuid,credential_version bigint,
          proposed_id uuid,digest bytea,body_digest bytea,schema_ver integer,protected_body text)
        RETURNS TABLE(inbox_id uuid,status text) LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE existing integration.direct_event_inbox%ROWTYPE; snapshot_revision bigint; inserted integer;
        BEGIN
          IF NOT integration.lock_direct_inbox_authority(t,conn,reference,credential_version) THEN
            RETURN QUERY SELECT NULL::uuid,'inactive'::text; RETURN;
          END IF;
          SELECT * INTO existing FROM integration.direct_event_inbox i
            WHERE (i.tenant_id,i.connection_id,i.identity_digest)=(t,conn,digest);
          IF FOUND THEN
            RETURN QUERY SELECT existing.id,CASE WHEN existing.body_hash=body_digest AND existing.schema_version=schema_ver
              THEN 'duplicate'::text ELSE 'conflict'::text END; RETURN;
          END IF;
          SELECT r.revision INTO snapshot_revision FROM integration.direct_event_subscription_revision r
            WHERE (r.tenant_id,r.connection_id)=(t,conn) FOR UPDATE;
          IF NOT FOUND THEN RETURN QUERY SELECT NULL::uuid,'unavailable'::text; RETURN; END IF;
          SELECT * INTO existing FROM integration.direct_event_inbox i
            WHERE (i.tenant_id,i.connection_id,i.identity_digest)=(t,conn,digest);
          IF FOUND THEN
            RETURN QUERY SELECT existing.id,CASE WHEN existing.body_hash=body_digest AND existing.schema_version=schema_ver
              THEN 'duplicate'::text ELSE 'conflict'::text END; RETURN;
          END IF;
          IF NOT EXISTS (SELECT FROM integration.direct_event_catalog c
              WHERE (c.tenant_id,c.connection_id,c.schema_version,c.active)=(t,conn,schema_ver,true)) THEN
            RETURN QUERY SELECT NULL::uuid,'scope_denied'::text; RETURN;
          END IF;
          IF protected_body IS NULL OR protected_body !~ '^vault:v[1-9][0-9]*:[A-Za-z0-9+/]+={0,2}$' THEN
            RETURN QUERY SELECT NULL::uuid,'unavailable'::text; RETURN;
          END IF;
          INSERT INTO integration.direct_event_inbox(tenant_id,id,connection_id,identity_digest,body_hash,schema_version,ciphertext,subscription_revision)
            VALUES(t,proposed_id,conn,digest,body_digest,schema_ver,protected_body,snapshot_revision);
          INSERT INTO integration.direct_event_work(tenant_id,inbox_id,workflow_id,workflow_version)
            SELECT t,proposed_id,s.workflow_id,s.workflow_version FROM integration.direct_event_subscriptions s
            WHERE (s.tenant_id,s.connection_id,s.schema_version)=(t,conn,schema_ver);
          GET DIAGNOSTICS inserted=ROW_COUNT;
          IF inserted=0 THEN UPDATE integration.direct_event_inbox i SET delivery_status='no_subscription'
            WHERE (i.tenant_id,i.id)=(t,proposed_id); END IF;
          RETURN QUERY SELECT proposed_id,'accepted'::text;
        END $f$;
        REVOKE ALL ON FUNCTION integration.admit_direct_inbox(uuid,uuid,uuid,bigint,uuid,bytea,bytea,integer,text) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_event_inbox,integration.direct_event_subscription_revision,integration.direct_event_subscriptions IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_event_inbox NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_event_subscription_revision NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_event_subscriptions NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_event_inbox) OR EXISTS (SELECT FROM integration.direct_event_subscription_revision)
             OR EXISTS (SELECT FROM integration.direct_event_subscriptions) THEN RAISE EXCEPTION 'DIRECT_INBOX_SNAPSHOT_ROLLBACK_UNSAFE'; END IF;
        END $f$;
        DROP FUNCTION integration.admit_direct_inbox(uuid,uuid,uuid,bigint,uuid,bytea,bytea,integer,text);
        ALTER TABLE integration.direct_event_inbox DROP COLUMN delivery_status;
        DROP TABLE integration.direct_event_subscriptions;
        DROP TABLE integration.direct_event_subscription_revision;
        """);
}
