using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Schema support only. It provides no activation, credential provisioning,
// issuer/receiver verification or application grant.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128640000_InstallationActiveState")]
public sealed class InstallationActiveState : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installation_credential_intents ADD CONSTRAINT installation_credential_generation_owner_key UNIQUE(tenant_id,installation_id,approval_revision,generation_id);
        ALTER TABLE platform.installations ADD COLUMN active_generation_id uuid, ADD COLUMN last_health_at timestamptz;
        ALTER TABLE platform.installations ADD CONSTRAINT installation_active_generation_fk
          FOREIGN KEY(tenant_id,id,active_approval_revision,active_generation_id) REFERENCES platform.installation_credential_intents(tenant_id,installation_id,approval_revision,generation_id) ON DELETE RESTRICT;
        ALTER TABLE platform.installations DROP CONSTRAINT installations_phase_check;
        ALTER TABLE platform.installations ADD CONSTRAINT installations_phase_check CHECK(phase IN
          ('pending_manifest','awaiting_egress_consent','fetching_schemas','pending_approval','activating','active','degraded','disabled','failed','uninstalled'));
        ALTER TABLE platform.installations ADD CONSTRAINT installations_active_evidence_check CHECK(
          phase NOT IN ('active','degraded') OR (active_approval_revision IS NOT NULL AND active_generation_id IS NOT NULL AND last_health_at IS NOT NULL AND isfinite(last_health_at)));
        DO $b$ DECLARE definition text; updated text; BEGIN
          SELECT pg_get_functiondef('platform.get_installation_schema_summary(uuid,uuid)'::regprocedure) INTO definition;
          updated:=replace(definition,'i.phase IN (''pending_approval'',''activating'',''failed'',''uninstalled'')',
            'i.phase IN (''pending_approval'',''activating'',''active'',''degraded'',''disabled'',''failed'',''uninstalled'')');
          IF updated=definition THEN RAISE EXCEPTION 'schema summary function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'active state downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_credential_intents IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; definition text; updated text; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations WHERE phase IN ('active','degraded','disabled') OR active_generation_id IS NOT NULL OR last_health_at IS NOT NULL) THEN
              RAISE EXCEPTION 'active installation evidence exists; use a forward fix';
            END IF;
          END LOOP;
          SELECT pg_get_functiondef('platform.get_installation_schema_summary(uuid,uuid)'::regprocedure) INTO definition;
          updated:=replace(definition,'i.phase IN (''pending_approval'',''activating'',''active'',''degraded'',''disabled'',''failed'',''uninstalled'')',
            'i.phase IN (''pending_approval'',''activating'',''failed'',''uninstalled'')');
          IF updated=definition THEN RAISE EXCEPTION 'schema summary function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        ALTER TABLE platform.installations DROP CONSTRAINT installations_active_evidence_check;
        ALTER TABLE platform.installations DROP CONSTRAINT installations_phase_check;
        ALTER TABLE platform.installations ADD CONSTRAINT installations_phase_check CHECK(phase IN
          ('pending_manifest','awaiting_egress_consent','fetching_schemas','pending_approval','activating','failed','uninstalled'));
        ALTER TABLE platform.installations DROP CONSTRAINT installation_active_generation_fk;
        ALTER TABLE platform.installations DROP COLUMN active_generation_id, DROP COLUMN last_health_at;
        ALTER TABLE platform.installation_credential_intents DROP CONSTRAINT installation_credential_generation_owner_key;
        """);
}
