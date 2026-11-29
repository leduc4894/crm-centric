using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Resume only an existing durable retirement intent. Vault still verifies the
// exact version before deletion; missing/unknown Vault state never means success.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128610000_InstallationVaultRetirementResume")]
public sealed class InstallationVaultRetirementResume : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ DECLARE definition text; updated text; BEGIN
          SELECT pg_get_functiondef('platform.begin_installation_vault_retirement(uuid,uuid,uuid,text,text)'::regprocedure) INTO definition;
          updated:=replace(definition,
            $old$IF NOT FOUND THEN RETURN; END IF;
          INSERT INTO audit.entries$old$,
            $new$IF NOT FOUND THEN
            RETURN QUERY SELECT c.generation_id,c.binding_fingerprint,c.correlation_id FROM platform.installation_credential_intents c
              WHERE c.tenant_id=t AND c.installation_id=installation AND c.operation_id=operation AND c.state='vault_retiring' AND c.vault_version=1;
            RETURN;
          END IF;
          INSERT INTO audit.entries$new$);
          IF updated=definition OR position('c.state=''vault_retiring'' AND c.vault_version=1' in updated)=0 THEN
            RAISE EXCEPTION 'vault retirement function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        REVOKE ALL ON FUNCTION platform.begin_installation_vault_retirement(uuid,uuid,uuid,text,text) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'vault retirement resume downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_credential_intents IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE definition text; updated text; tenant record; BEGIN
          FOR tenant IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',tenant.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_credential_intents WHERE state='vault_retiring') THEN
              RAISE EXCEPTION 'vault retirement in progress; use a forward fix'; END IF;
          END LOOP;
          SELECT pg_get_functiondef('platform.begin_installation_vault_retirement(uuid,uuid,uuid,text,text)'::regprocedure) INTO definition;
          updated:=replace(definition,
            $old$IF NOT FOUND THEN
            RETURN QUERY SELECT c.generation_id,c.binding_fingerprint,c.correlation_id FROM platform.installation_credential_intents c
              WHERE c.tenant_id=t AND c.installation_id=installation AND c.operation_id=operation AND c.state='vault_retiring' AND c.vault_version=1;
            RETURN;
          END IF;
          INSERT INTO audit.entries$old$,
            $new$IF NOT FOUND THEN RETURN; END IF;
          INSERT INTO audit.entries$new$);
          IF updated=definition THEN RAISE EXCEPTION 'vault retirement function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        """);
}
