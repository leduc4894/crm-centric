using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128700000_InstallationDisableRetryFence")]
public sealed class InstallationDisableRetryFence : Migration
{
    private const string Old="IF v_phase='disabled' AND v_actor_issuer=iss AND v_actor_subject=sub THEN RETURN v_state; END IF;";
    private const string New="IF v_phase='disabled' AND v_revision>1 AND v_revision-1=requested AND v_actor_issuer=iss AND v_actor_subject=sub AND EXISTS(SELECT FROM platform.installation_disable_intents d WHERE d.tenant_id=t AND d.installation_id=installation AND d.requested_revision=requested AND d.generation_id=v_generation AND d.approval_revision=v_approval) THEN RETURN v_state; END IF;";
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ DECLARE definition text; updated text; BEGIN
          SELECT pg_get_functiondef('platform.begin_installation_disable(uuid,uuid,text,text,bigint,uuid)'::regprocedure) INTO definition;
          updated:=replace(definition,$old${{Old}}$old$,$new${{New}}$new$);
          IF updated=definition OR position($old${{Old}}$old$ IN updated)>0 THEN RAISE EXCEPTION 'disable retry guard unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'disable retry downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_disable_intents IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; definition text; updated text; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_disable_intents) THEN RAISE EXCEPTION 'disable intent exists; use a forward fix'; END IF;
          END LOOP;
          SELECT pg_get_functiondef('platform.begin_installation_disable(uuid,uuid,text,text,bigint,uuid)'::regprocedure) INTO definition;
          updated:=replace(definition,$new${{New}}$new$,$old${{Old}}$old$);
          IF updated=definition THEN RAISE EXCEPTION 'disable retry guard unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        """);
}
