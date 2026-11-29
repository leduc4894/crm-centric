using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128780000_InstallationUninstallRequestAudit")]
public sealed class InstallationUninstallRequestAudit : Migration
{
    private const string Actions="'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','installation.accepted','installation.egress_consent','installation.approved','installation.uninstalled','installation.vault_retirement_requested','installation.vault_retired','installation.credential_delivered','installation.disable_requested','installation.issuer_bound','installation.issuer_revoked','installation.disabled'";
    private const string Insert="""
          INSERT INTO platform.installation_uninstall_requests(tenant_id,installation_id,requested_revision,operation_id,actor_issuer,actor_subject,correlation_id)
            VALUES(t,installation,expected,v_operation,iss,sub,correlation);
        """;
    private const string Audit="""
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,iss,sub,'installation.uninstall_requested',installation,'Uninstall requested; credential revocation pending',correlation::text);
        """;
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        LOCK TABLE platform.installation_uninstall_requests,audit.entries IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}},'installation.uninstall_requested'));
        DO $b$ DECLARE tenant record; definition text; updated text; BEGIN
          FOR tenant IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',tenant.id::text,true);
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
              SELECT gen_random_uuid(),r.tenant_id,r.actor_issuer,r.actor_subject,'installation.uninstall_requested',r.installation_id,'Existing uninstall request recorded',r.correlation_id::text
              FROM platform.installation_uninstall_requests r;
          END LOOP;
          SELECT pg_get_functiondef('platform.request_installation_uninstall(uuid,uuid,text,text,bigint,uuid)'::regprocedure) INTO definition;
          updated:=replace(definition,$old${{Insert}}$old$,$new${{Insert}}
        {{Audit}}$new$);
          IF updated=definition THEN RAISE EXCEPTION 'uninstall request audit guard unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        LOCK TABLE platform.installation_uninstall_requests,audit.entries IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE tenant record; definition text; updated text; BEGIN
          IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'uninstall audit downgrade requires read committed'; END IF;
          FOR tenant IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',tenant.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_uninstall_requests) OR EXISTS(SELECT FROM audit.entries WHERE action='installation.uninstall_requested')
              THEN RAISE EXCEPTION 'uninstall request audit exists; use a forward fix'; END IF;
          END LOOP;
          SELECT pg_get_functiondef('platform.request_installation_uninstall(uuid,uuid,text,text,bigint,uuid)'::regprocedure) INTO definition;
          updated:=replace(definition,$new${{Insert}}
        {{Audit}}$new$,$old${{Insert}}$old$);
          IF updated=definition THEN RAISE EXCEPTION 'uninstall request audit guard unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}}));
        """);
}
