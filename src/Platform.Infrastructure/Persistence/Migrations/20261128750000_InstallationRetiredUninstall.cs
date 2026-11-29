using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128750000_InstallationRetiredUninstall")]
public sealed class InstallationRetiredUninstall : Migration
{
    private const string Original="""
          IF v_phase NOT IN ('pending_manifest','awaiting_egress_consent','fetching_schemas','pending_approval','failed') OR
            EXISTS(SELECT FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.installation_id=installation) THEN RETURN 'remediation'; END IF;
        """;
    private const string Replacement="""
          IF v_phase='disabled' THEN
            IF NOT EXISTS(SELECT FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.installation_id=installation)
              OR EXISTS(SELECT FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.installation_id=installation
                AND (c.state<>'vault_retired' OR NOT EXISTS(SELECT FROM platform.installation_disable_intents d WHERE d.tenant_id=c.tenant_id AND d.installation_id=c.installation_id
                  AND d.approval_revision=c.approval_revision AND d.generation_id=c.generation_id AND d.state='completed' AND d.issuer_revoked_at IS NOT NULL AND d.vault_retired_at IS NOT NULL)))
              THEN RETURN 'remediation'; END IF;
          ELSE
            IF v_phase NOT IN ('pending_manifest','awaiting_egress_consent','fetching_schemas','pending_approval','failed') OR
              EXISTS(SELECT FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.installation_id=installation) THEN RETURN 'remediation'; END IF;
          END IF;
        """;
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ DECLARE definition text; updated text; BEGIN
          SELECT pg_get_functiondef('platform.uninstall_pending_installation(uuid,uuid,text,text,bigint,uuid)'::regprocedure) INTO definition;
          updated:=replace(definition,$old${{Original}}$old$,$new${{Replacement}}$new$);
          IF updated=definition THEN RAISE EXCEPTION 'uninstall guard unexpected'; END IF;
          updated:=replace(updated,'''Pending installation uninstalled''','''Installation uninstalled''');
          EXECUTE updated;
        END $b$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        LOCK TABLE platform.installations,platform.installation_credential_intents,platform.installation_disable_intents IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE tenant record; definition text; updated text; BEGIN
          IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'retired uninstall downgrade requires read committed'; END IF;
          FOR tenant IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',tenant.id::text,true);
            IF EXISTS(SELECT FROM platform.installations i JOIN platform.installation_credential_intents c ON c.tenant_id=i.tenant_id AND c.installation_id=i.id WHERE i.phase='uninstalled')
              THEN RAISE EXCEPTION 'retired uninstall exists; use a forward fix'; END IF;
          END LOOP;
          SELECT pg_get_functiondef('platform.uninstall_pending_installation(uuid,uuid,text,text,bigint,uuid)'::regprocedure) INTO definition;
          updated:=replace(definition,$new${{Replacement}}$new$,$old${{Original}}$old$);
          IF updated=definition THEN RAISE EXCEPTION 'uninstall guard unexpected'; END IF;
          updated:=replace(updated,'''Installation uninstalled''','''Pending installation uninstalled''');
          EXECUTE updated;
        END $b$;
        """);
}
