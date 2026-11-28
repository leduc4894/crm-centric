using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128020000_InstallationStorage")]
public sealed class InstallationStorage : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.installations (
            tenant_id uuid NOT NULL REFERENCES platform.tenants(id) ON DELETE RESTRICT,
            id uuid NOT NULL,
            manifest_url text NOT NULL CHECK (length(manifest_url) BETWEEN 1 AND 4096),
            actor_issuer text NOT NULL CHECK (length(btrim(actor_issuer)) > 0),
            actor_subject text NOT NULL CHECK (length(btrim(actor_subject)) > 0),
            idempotency_key uuid NOT NULL,
            request_hash bytea NOT NULL CHECK (octet_length(request_hash) = 32),
            correlation_id uuid NOT NULL,
            revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
            phase text NOT NULL DEFAULT 'pending_manifest' CHECK (phase IN ('pending_manifest','failed','uninstalled')),
            created_at timestamptz NOT NULL DEFAULT now(),
            PRIMARY KEY (tenant_id,id),
            UNIQUE (tenant_id,actor_issuer,actor_subject,idempotency_key)
        );
        CREATE TABLE platform.installation_work (
            tenant_id uuid NOT NULL,
            id uuid NOT NULL,
            installation_id uuid NOT NULL,
            state text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending','leased','completed','failed')),
            attempt integer NOT NULL DEFAULT 0 CHECK (attempt >= 0),
            claim_token bigint NOT NULL DEFAULT 0 CHECK (claim_token >= 0),
            lease_until timestamptz,
            next_attempt_at timestamptz NOT NULL DEFAULT now(),
            PRIMARY KEY (tenant_id,id),
            UNIQUE (tenant_id,installation_id),
            FOREIGN KEY (tenant_id,installation_id) REFERENCES platform.installations(tenant_id,id) ON DELETE RESTRICT,
            CHECK ((state = 'leased') = (lease_until IS NOT NULL))
        );
        CREATE INDEX installation_work_claim ON platform.installation_work(tenant_id,state,next_attempt_at);
        ALTER TABLE platform.installations ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installations FORCE ROW LEVEL SECURITY;
        CREATE POLICY installations_tenant ON platform.installations
            USING (tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
            WITH CHECK (tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        ALTER TABLE platform.installation_work ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_work FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_work_tenant ON platform.installation_work
            USING (tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
            WITH CHECK (tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installations, platform.installation_work FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        -- A stale repeatable-read snapshot could miss a committed installation.
        DO $body$ BEGIN
            IF current_setting('transaction_isolation') <> 'read committed' THEN
                RAISE EXCEPTION 'installation downgrade requires read committed isolation';
            END IF;
        END $body$;
        LOCK TABLE platform.installations, platform.installation_work IN ACCESS EXCLUSIVE MODE;
        DO $body$ DECLARE tenant_row record; BEGIN
            FOR tenant_row IN SELECT id FROM platform.tenants LOOP
                PERFORM set_config('crm.tenant_id',tenant_row.id::text,true);
                IF EXISTS(SELECT FROM platform.installations) OR EXISTS(SELECT FROM platform.installation_work) THEN
                    RAISE EXCEPTION 'installation data exists; back up and use a forward fix';
                END IF;
            END LOOP;
        END $body$;
        DROP TABLE platform.installation_work;
        DROP TABLE platform.installations;
        """);
}
