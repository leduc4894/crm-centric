using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201001100_PreserveHeldInstallationsOnTruncate")]
public sealed class PreserveHeldInstallationsOnTruncate : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.preserve_installations_on_truncate() RETURNS trigger
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE tenant uuid; original_tenant text:=current_setting('crm.tenant_id',true);
        BEGIN
          -- TRUNCATE holds ACCESS EXCLUSIVE. Each tenant probe needs a current snapshot.
          IF current_setting('transaction_isolation') <> 'read committed' OR row_security_active('platform.tenants') THEN
            RAISE check_violation USING MESSAGE='INSTALL_ACTIVATION_BARRIERS_PENDING',DETAIL=gen_random_uuid()::text;
          END IF;
          FOR tenant IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',tenant::text,true);
            IF EXISTS(SELECT FROM platform.installations WHERE tenant_id=tenant AND activation_hold IS NOT NULL) THEN
              RAISE check_violation USING MESSAGE='INSTALL_ACTIVATION_BARRIERS_PENDING',DETAIL=gen_random_uuid()::text;
            END IF;
          END LOOP;
          PERFORM set_config('crm.tenant_id',coalesce(original_tenant,''),true);
          RETURN NULL;
        END $f$;
        REVOKE ALL ON FUNCTION platform.preserve_installations_on_truncate() FROM PUBLIC;
        CREATE TRIGGER preserve_installations_on_truncate BEFORE TRUNCATE ON platform.installations
          FOR EACH STATEMENT EXECUTE FUNCTION platform.preserve_installations_on_truncate();
        ALTER TABLE platform.installations ENABLE ALWAYS TRIGGER preserve_installations_on_truncate;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installations IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE platform.installations NO FORCE ROW LEVEL SECURITY;
        DO $b$ BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' OR row_security_active('platform.installations')
             OR EXISTS(SELECT FROM platform.installations WHERE activation_hold IS NOT NULL) THEN
            RAISE EXCEPTION 'activation hold downgrade unsafe; use a forward fix';
          END IF;
        END $b$;
        ALTER TABLE platform.installations FORCE ROW LEVEL SECURITY;
        DROP TRIGGER preserve_installations_on_truncate ON platform.installations;
        DROP FUNCTION platform.preserve_installations_on_truncate();
        """);
}
