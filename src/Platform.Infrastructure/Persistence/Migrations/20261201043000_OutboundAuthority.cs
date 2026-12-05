using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201043000_OutboundAuthority")]
public sealed class OutboundAuthority : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE TABLE integration.outbound_issuers (
            id uuid PRIMARY KEY,
            issuer text COLLATE "C" NOT NULL UNIQUE
                CHECK (length(issuer)<=2048 AND issuer ~ '^https://[^[:space:]?#@]+$'),
            enabled boolean NOT NULL DEFAULT true
        );
        CREATE FUNCTION integration.valid_outbound_scopes(s text[]) RETURNS boolean
        LANGUAGE sql IMMUTABLE STRICT SET search_path=pg_catalog AS $f$
            SELECT array_ndims(s)=1 AND cardinality(s) BETWEEN 1 AND 64
                AND cardinality(s)=(SELECT count(DISTINCT v COLLATE "C") FROM unnest(s) v)
                AND NOT EXISTS (SELECT FROM unnest(s) v WHERE v !~ '^[A-Za-z0-9._:/-]+$' OR length(v)>256)
        $f$;
        REVOKE ALL ON FUNCTION integration.valid_outbound_scopes(text[]) FROM PUBLIC;
        CREATE TABLE integration.outbound_registrations (
            id uuid PRIMARY KEY,
            tenant_id uuid NOT NULL,
            installation_id uuid NOT NULL,
            purpose text COLLATE "C" NOT NULL CHECK (purpose IN ('panel','action')),
            issuer_id uuid NOT NULL REFERENCES integration.outbound_issuers(id),
            client_id text COLLATE "C" NOT NULL CHECK (length(client_id)<=256 AND client_id ~ '^[A-Za-z0-9._:/-]+$'),
            audience text COLLATE "C" NOT NULL CHECK (length(audience)<=256 AND audience ~ '^[A-Za-z0-9._:/-]+$'),
            scopes text[] NOT NULL CHECK (integration.valid_outbound_scopes(scopes)),
            receiver_key bytea NOT NULL CHECK (octet_length(receiver_key)=32),
            revision bigint NOT NULL DEFAULT 1 CHECK (revision>0),
            disabled boolean NOT NULL DEFAULT false,
            UNIQUE (issuer_id,client_id),
            UNIQUE (tenant_id,installation_id,purpose,revision),
            FOREIGN KEY (tenant_id,installation_id) REFERENCES integration.installations(tenant_id,id)
        );
        ALTER TABLE integration.outbound_registrations ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.outbound_registrations FORCE ROW LEVEL SECURITY;
        CREATE POLICY outbound_registration_tenant ON integration.outbound_registrations
            USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.outbound_issuers,integration.outbound_registrations FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.outbound_registrations,integration.outbound_issuers IN ACCESS EXCLUSIVE MODE;
        DO $f$ BEGIN
            IF EXISTS (SELECT FROM integration.outbound_issuers) THEN
                RAISE EXCEPTION 'OUTBOUND_ENROLLMENT_ROLLBACK_FENCED' USING ERRCODE='23514';
            END IF;
        END $f$;
        DROP TABLE integration.outbound_registrations,integration.outbound_issuers;
        DROP FUNCTION integration.valid_outbound_scopes(text[]);
        """);
}
