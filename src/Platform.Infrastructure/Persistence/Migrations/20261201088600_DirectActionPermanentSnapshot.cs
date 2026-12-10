using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Platform.Infrastructure.Persistence.Migrations;
[DbContext(typeof(PlatformDbContext))]
[Migration("20261201088600_DirectActionPermanentSnapshot")]
public sealed class DirectActionPermanentSnapshot : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        ALTER TABLE integration.direct_action_outbox ADD COLUMN permanent_dedup_v1 boolean NOT NULL DEFAULT false;
        CREATE FUNCTION integration.pin_permanent_dedup_snapshot() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          SELECT c.permanent_dedup_v1 INTO NEW.permanent_dedup_v1 FROM integration.direct_action_catalog c
            WHERE (c.tenant_id,c.connection_id,c.schema_version)=(NEW.tenant_id,NEW.connection_id,NEW.catalog_version);
          IF NOT FOUND THEN RAISE EXCEPTION 'DIRECT_ACTION_CATALOG_UNAVAILABLE' USING ERRCODE='23503'; END IF;
          RETURN NEW;
        END $f$;
        CREATE TRIGGER pin_permanent_dedup_snapshot BEFORE INSERT ON integration.direct_action_outbox FOR EACH ROW EXECUTE FUNCTION integration.pin_permanent_dedup_snapshot();
        CREATE FUNCTION integration.guard_permanent_dedup_snapshot() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          IF NEW.permanent_dedup_v1 IS DISTINCT FROM OLD.permanent_dedup_v1 THEN
            RAISE EXCEPTION 'DIRECT_ACTION_PERMANENT_SNAPSHOT_IMMUTABLE' USING ERRCODE='23514';
          END IF;
          RETURN NEW;
        END $f$;
        CREATE TRIGGER guard_permanent_dedup_snapshot BEFORE UPDATE ON integration.direct_action_outbox FOR EACH ROW EXECUTE FUNCTION integration.guard_permanent_dedup_snapshot();
        REVOKE ALL ON FUNCTION integration.pin_permanent_dedup_snapshot(),integration.guard_permanent_dedup_snapshot() FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DO $f$ BEGIN RAISE EXCEPTION 'DIRECT_ACTION_PERMANENT_SNAPSHOT_ROLLBACK_UNSAFE'; END $f$;
        """);
}
