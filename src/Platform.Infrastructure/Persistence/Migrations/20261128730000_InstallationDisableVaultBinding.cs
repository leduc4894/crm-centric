using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Worker records this only after an exact Vault read verified the binding. It
// does not itself verify Vault contents or authorize an external operation.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128730000_InstallationDisableVaultBinding")]
public sealed class InstallationDisableVaultBinding : Migration
{
    private const string Guard="IF NOT FOUND OR v.issuer_revoked_at IS NULL OR v.credential_operation IS DISTINCT FROM credential OR v.generation_id IS DISTINCT FROM generation THEN RETURN false; END IF;";
    private const string Fence="IF NOT EXISTS(SELECT FROM platform.installation_disable_intents d WHERE d.tenant_id=t AND d.operation_id=operation AND d.vault_binding_verified_at IS NOT NULL) THEN RETURN false; END IF;";
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        ALTER TABLE platform.installation_disable_intents ADD COLUMN vault_binding_verified_at timestamptz;
        CREATE FUNCTION platform.record_installation_vault_binding_verified(t uuid,operation uuid,token bigint,credential uuid,generation uuid,fingerprint text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v record;
        BEGIN
          SELECT * INTO v FROM platform.lock_installation_disable_lease(t,operation,token);
          IF NOT FOUND OR v.issuer_revoked_at IS NULL OR v.credential_operation IS DISTINCT FROM credential OR v.generation_id IS DISTINCT FROM generation
            OR fingerprint IS NULL OR fingerprint !~ '^[a-f0-9]{64}$' THEN RETURN false; END IF;
          PERFORM c.operation_id FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.operation_id=credential AND c.generation_id=generation
            AND c.binding_fingerprint=fingerprint AND c.state='stored' AND c.vault_version=1 FOR SHARE;
          IF NOT FOUND THEN RETURN false; END IF;
          UPDATE platform.installation_disable_intents d SET vault_binding_verified_at=coalesce(d.vault_binding_verified_at,clock_timestamp()),updated_at=clock_timestamp()
            WHERE d.tenant_id=t AND d.operation_id=operation;
          RETURN FOUND;
        END $f$;
        REVOKE ALL ON FUNCTION platform.record_installation_vault_binding_verified(uuid,uuid,bigint,uuid,uuid,text) FROM PUBLIC;
        DO $b$ DECLARE definition text; updated text; BEGIN
          SELECT pg_get_functiondef('platform.begin_installation_vault_disable(uuid,uuid,bigint,uuid,uuid)'::regprocedure) INTO definition;
          updated:=replace(definition,$old${{Guard}}$old$,$new${{Guard}} {{Fence}}$new$);
          IF updated=definition OR position($fence${{Fence}}$fence$ IN updated)=0 THEN RAISE EXCEPTION 'vault binding guard unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'vault binding downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_disable_intents IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; definition text; updated text; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_disable_intents) THEN RAISE EXCEPTION 'disable intent exists; use a forward fix'; END IF;
          END LOOP;
          SELECT pg_get_functiondef('platform.begin_installation_vault_disable(uuid,uuid,bigint,uuid,uuid)'::regprocedure) INTO definition;
          updated:=replace(definition,$new${{Guard}} {{Fence}}$new$,$old${{Guard}}$old$);
          IF updated=definition THEN RAISE EXCEPTION 'vault binding guard unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        DROP FUNCTION platform.record_installation_vault_binding_verified(uuid,uuid,bigint,uuid,uuid,text);
        ALTER TABLE platform.installation_disable_intents DROP COLUMN vault_binding_verified_at;
        """);
}
