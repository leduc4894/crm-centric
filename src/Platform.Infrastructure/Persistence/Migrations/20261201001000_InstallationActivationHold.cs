using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201001000_InstallationActivationHold")]
public sealed class InstallationActivationHold : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installations ADD COLUMN activation_hold uuid;
        CREATE FUNCTION platform.enforce_installation_activation_hold() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE correlation uuid;
        BEGIN
          IF TG_OP <> 'INSERT' AND OLD.activation_hold IS NOT NULL THEN
            correlation:=OLD.activation_hold;
            IF TG_OP='DELETE' OR (NEW.tenant_id,NEW.id,NEW.activation_hold) IS DISTINCT FROM
                                 (OLD.tenant_id,OLD.id,OLD.activation_hold) THEN
              RAISE check_violation USING MESSAGE='INSTALL_ACTIVATION_BARRIERS_PENDING',DETAIL=correlation::text;
            END IF;
          END IF;
          IF TG_OP <> 'DELETE' AND NEW.activation_hold IS NOT NULL AND
             (NEW.phase IN ('active','degraded') OR NEW.active_generation_id IS NOT NULL) THEN
            RAISE check_violation USING MESSAGE='INSTALL_ACTIVATION_BARRIERS_PENDING',DETAIL=NEW.activation_hold::text;
          END IF;
          RETURN NULL;
        END $f$;
        REVOKE ALL ON FUNCTION platform.enforce_installation_activation_hold() FROM PUBLIC;
        CREATE TRIGGER enforce_installation_activation_hold AFTER INSERT OR UPDATE OR DELETE ON platform.installations
          FOR EACH ROW EXECUTE FUNCTION platform.enforce_installation_activation_hold();
        ALTER TABLE platform.installations ENABLE ALWAYS TRIGGER enforce_installation_activation_hold;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installations IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE platform.installations NO FORCE ROW LEVEL SECURITY;
        DO $b$ BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' OR row_security_active('platform.installations') OR
             EXISTS(SELECT FROM platform.installations WHERE activation_hold IS NOT NULL) THEN
            RAISE EXCEPTION 'activation hold downgrade unsafe; use a forward fix';
          END IF;
        END $b$;
        ALTER TABLE platform.installations FORCE ROW LEVEL SECURITY;
        DROP TRIGGER enforce_installation_activation_hold ON platform.installations;
        DROP FUNCTION platform.enforce_installation_activation_hold();
        ALTER TABLE platform.installations DROP COLUMN activation_hold;
        """);
}
