using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128220000_InstallationInternalFailure")]
public sealed class InstallationInternalFailure : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installations DROP CONSTRAINT installation_failure_shape;
        ALTER TABLE platform.installations ADD CONSTRAINT installation_failure_shape CHECK
          ((failure_reason IS NULL AND failure_retryable IS NULL) OR
           (failure_reason IS NOT NULL AND failure_reason IN ('INSTALL_FETCH_TIMEOUT','INSTALL_FETCH_TRANSPORT','INSTALL_MANIFEST_INVALID','INSTALL_SIGNATURE_INVALID','INSTALL_RETRY_EXHAUSTED','INSTALL_INTERNAL_ERROR') AND failure_retryable IS NOT NULL AND phase='failed'));
        DO $b$ DECLARE definition text; updated text; BEGIN
          SELECT pg_get_functiondef('platform.fail_installation_work(uuid,uuid,bigint,text)'::regprocedure) INTO definition;
          updated:=replace(definition, '''INSTALL_SIGNATURE_INVALID'') THEN RETURN false;', '''INSTALL_SIGNATURE_INVALID'',''INSTALL_INTERNAL_ERROR'') THEN RETURN false;');
          IF updated=definition THEN RAISE EXCEPTION 'installation failure function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'failure reason downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_work IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; definition text; updated text; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations WHERE failure_reason='INSTALL_INTERNAL_ERROR') THEN RAISE EXCEPTION 'internal failures exist; use a forward fix'; END IF;
          END LOOP;
          SELECT pg_get_functiondef('platform.fail_installation_work(uuid,uuid,bigint,text)'::regprocedure) INTO definition;
          updated:=replace(definition, '''INSTALL_SIGNATURE_INVALID'',''INSTALL_INTERNAL_ERROR'') THEN RETURN false;', '''INSTALL_SIGNATURE_INVALID'') THEN RETURN false;');
          IF updated=definition THEN RAISE EXCEPTION 'installation failure function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        ALTER TABLE platform.installations DROP CONSTRAINT installation_failure_shape;
        ALTER TABLE platform.installations ADD CONSTRAINT installation_failure_shape CHECK
          ((failure_reason IS NULL AND failure_retryable IS NULL) OR
           (failure_reason IS NOT NULL AND failure_reason IN ('INSTALL_FETCH_TIMEOUT','INSTALL_FETCH_TRANSPORT','INSTALL_MANIFEST_INVALID','INSTALL_SIGNATURE_INVALID','INSTALL_RETRY_EXHAUSTED') AND failure_retryable IS NOT NULL AND phase='failed'));
        """);
}
