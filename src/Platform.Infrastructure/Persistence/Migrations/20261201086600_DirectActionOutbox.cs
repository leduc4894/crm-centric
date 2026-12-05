using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201086600_DirectActionOutbox")]
public sealed class DirectActionOutbox : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE TABLE integration.direct_action_outbox (
          tenant_id uuid NOT NULL,
          id uuid NOT NULL,
          operation_id uuid NOT NULL,
          connection_id uuid NOT NULL,
          connection_version bigint NOT NULL CHECK(connection_version>0),
          catalog_version integer NOT NULL CHECK(catalog_version>0),
          contact_id uuid,
          contact_version bigint,
          origin text NOT NULL CHECK(length(origin) BETWEEN 1 AND 2048),
          method text NOT NULL CHECK(method IN ('GET','POST','PUT','PATCH','DELETE')),
          path text NOT NULL CHECK(length(path) BETWEEN 1 AND 2048 AND path ~ '^/[A-Za-z0-9._~/-]*$' AND path NOT LIKE '%//%' AND path !~ '(^|/)\.\.?(/|$)'),
          input_schema jsonb NOT NULL CHECK(jsonb_typeof(input_schema)='object'),
          output_schema jsonb NOT NULL CHECK(jsonb_typeof(output_schema)='object'),
          delivery_guarantee text NOT NULL CHECK(delivery_guarantee IN ('unverified','receiver_idempotent')),
          completion_guarantee text NOT NULL CHECK(completion_guarantee IN ('unverified','synchronous_effect')),
          dedup_retention_seconds integer CHECK(dedup_retention_seconds>=86400),
          payload_hash bytea NOT NULL CHECK(octet_length(payload_hash)=32),
          ciphertext text CHECK(ciphertext IS NULL OR length(ciphertext) BETWEEN 1 AND 524288),
          state text NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','leased','sending','succeeded','retry_wait','terminal_failed','outcome_unknown')),
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY(tenant_id,id),
          UNIQUE(tenant_id,operation_id),
          FOREIGN KEY(tenant_id,connection_id) REFERENCES integration.direct_connections(tenant_id,id),
          FOREIGN KEY(tenant_id,connection_id,catalog_version) REFERENCES integration.direct_action_catalog(tenant_id,connection_id,schema_version),
          FOREIGN KEY(tenant_id,contact_id) REFERENCES crm.contacts(tenant_id,id),
          CHECK((contact_id IS NULL AND contact_version IS NULL) OR (contact_id IS NOT NULL AND contact_version>0)),
          CHECK((delivery_guarantee='unverified' AND dedup_retention_seconds IS NULL) OR (delivery_guarantee='receiver_idempotent' AND dedup_retention_seconds>=86400)),
          CHECK(ciphertext IS NOT NULL OR state IN ('succeeded','terminal_failed'))
        );
        CREATE TABLE integration.direct_action_attempt (
          tenant_id uuid NOT NULL,
          action_id uuid NOT NULL,
          attempt integer NOT NULL CHECK(attempt>0),
          permit_id uuid NOT NULL,
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY(tenant_id,action_id,attempt),
          UNIQUE(tenant_id,permit_id),
          FOREIGN KEY(tenant_id,action_id) REFERENCES integration.direct_action_outbox(tenant_id,id)
        );
        ALTER TABLE integration.direct_action_outbox ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_action_outbox_tenant ON integration.direct_action_outbox
          USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        ALTER TABLE integration.direct_action_attempt ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_attempt FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_action_attempt_tenant ON integration.direct_action_attempt
          USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.direct_action_outbox,integration.direct_action_attempt FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox, integration.direct_action_attempt IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_attempt NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_action_outbox) OR EXISTS (SELECT FROM integration.direct_action_attempt) THEN
            RAISE EXCEPTION 'DIRECT_ACTION_OUTBOX_ROLLBACK_UNSAFE';
          END IF;
        END $f$;
        DROP TABLE integration.direct_action_attempt;
        DROP TABLE integration.direct_action_outbox;
        """);
}
