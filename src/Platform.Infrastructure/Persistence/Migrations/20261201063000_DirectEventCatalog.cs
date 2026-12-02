using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201063000_DirectEventCatalog")]
public sealed class DirectEventCatalog : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE TABLE integration.direct_event_catalog (
            tenant_id uuid NOT NULL,
            connection_id uuid NOT NULL,
            schema_version integer NOT NULL CHECK (schema_version BETWEEN 1 AND 999999999),
            source text NOT NULL CHECK (length(source) BETWEEN 1 AND 2048),
            event_type text NOT NULL CHECK (length(event_type) BETWEEN 1 AND 512),
            email_pointer text NOT NULL CHECK (length(email_pointer) BETWEEN 1 AND 1024),
            data_schema jsonb NOT NULL CHECK (jsonb_typeof(data_schema) = 'object'),
            active boolean NOT NULL DEFAULT true,
            PRIMARY KEY (tenant_id, connection_id, schema_version),
            FOREIGN KEY (tenant_id, connection_id) REFERENCES integration.direct_connections(tenant_id,id)
        );
        ALTER TABLE integration.direct_event_catalog ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_event_catalog FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_event_catalog_tenant ON integration.direct_event_catalog
            USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
            WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        CREATE FUNCTION integration.guard_direct_event_catalog_immutability() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            IF TG_OP = 'DELETE' OR (NEW.tenant_id,NEW.connection_id,NEW.schema_version,NEW.source,NEW.event_type,NEW.email_pointer,NEW.data_schema)
                IS DISTINCT FROM (OLD.tenant_id,OLD.connection_id,OLD.schema_version,OLD.source,OLD.event_type,OLD.email_pointer,OLD.data_schema) THEN
                RAISE EXCEPTION 'DIRECT_EVENT_CATALOG_IMMUTABLE' USING ERRCODE='23514';
            END IF;
            RETURN NEW;
        END $f$;
        CREATE TRIGGER direct_event_catalog_immutable BEFORE UPDATE OR DELETE ON integration.direct_event_catalog
            FOR EACH ROW EXECUTE FUNCTION integration.guard_direct_event_catalog_immutability();
        REVOKE ALL ON FUNCTION integration.guard_direct_event_catalog_immutability() FROM PUBLIC;
        REVOKE ALL ON integration.direct_event_catalog FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_event_catalog IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_event_catalog NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS (SELECT FROM integration.direct_event_catalog) THEN
                RAISE EXCEPTION 'DIRECT_EVENT_CATALOG_ROLLBACK_UNSAFE';
            END IF;
        END $f$;
        DROP TABLE integration.direct_event_catalog;
        DROP FUNCTION integration.guard_direct_event_catalog_immutability();
        """);
}
