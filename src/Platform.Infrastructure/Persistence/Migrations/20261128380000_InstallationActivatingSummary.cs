using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128380000_InstallationActivatingSummary")]
public sealed class InstallationActivatingSummary : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ DECLARE definition text; updated text; BEGIN
          SELECT pg_get_functiondef('platform.get_installation_schema_summary(uuid,uuid)'::regprocedure) INTO definition;
          updated:=replace(definition,'i.phase IN (''pending_approval'',''failed'',''uninstalled'')','i.phase IN (''pending_approval'',''activating'',''failed'',''uninstalled'')');
          IF updated=definition THEN RAISE EXCEPTION 'schema summary function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'schema summary downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; definition text; updated text; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations) THEN RAISE EXCEPTION 'installation data exists; use a forward fix'; END IF;
          END LOOP;
          SELECT pg_get_functiondef('platform.get_installation_schema_summary(uuid,uuid)'::regprocedure) INTO definition;
          updated:=replace(definition,'i.phase IN (''pending_approval'',''activating'',''failed'',''uninstalled'')','i.phase IN (''pending_approval'',''failed'',''uninstalled'')');
          IF updated=definition THEN RAISE EXCEPTION 'schema summary function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        """);
}
