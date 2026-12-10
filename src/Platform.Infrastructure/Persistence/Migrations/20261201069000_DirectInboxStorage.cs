using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201069000_DirectInboxStorage")]
public sealed class DirectInboxStorage : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE TABLE integration.direct_event_inbox (
          tenant_id uuid NOT NULL,
          id uuid NOT NULL,
          connection_id uuid NOT NULL,
          identity_digest bytea NOT NULL CHECK(octet_length(identity_digest)=32),
          body_hash bytea NOT NULL CHECK(octet_length(body_hash)=32),
          schema_version integer NOT NULL CHECK(schema_version BETWEEN 1 AND 999999999),
          ciphertext text CHECK(ciphertext IS NULL OR length(ciphertext) BETWEEN 1 AND 524288),
          subscription_revision bigint NOT NULL CHECK(subscription_revision > 0),
          received_at timestamptz NOT NULL DEFAULT now(),
          PRIMARY KEY(tenant_id,id),
          UNIQUE(tenant_id,connection_id,identity_digest),
          FOREIGN KEY(tenant_id,connection_id) REFERENCES integration.direct_connections(tenant_id,id)
        );
        CREATE TABLE integration.direct_event_work (
          tenant_id uuid NOT NULL,
          inbox_id uuid NOT NULL,
          workflow_id uuid NOT NULL,
          workflow_version integer NOT NULL CHECK(workflow_version > 0),
          state text NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','leased','completed')),
          PRIMARY KEY(tenant_id,inbox_id,workflow_id,workflow_version),
          FOREIGN KEY(tenant_id,inbox_id) REFERENCES integration.direct_event_inbox(tenant_id,id)
        );
        ALTER TABLE integration.direct_event_inbox ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_event_inbox FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_event_inbox_tenant ON integration.direct_event_inbox
          USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        ALTER TABLE integration.direct_event_work ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_event_work FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_event_work_tenant ON integration.direct_event_work
          USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.direct_event_inbox, integration.direct_event_work FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_event_inbox, integration.direct_event_work IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_event_inbox NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_event_work NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_event_inbox) OR EXISTS (SELECT FROM integration.direct_event_work) THEN
            RAISE EXCEPTION 'DIRECT_INBOX_ROLLBACK_UNSAFE';
          END IF;
        END $f$;
        DROP TABLE integration.direct_event_work;
        DROP TABLE integration.direct_event_inbox;
        """);
}
