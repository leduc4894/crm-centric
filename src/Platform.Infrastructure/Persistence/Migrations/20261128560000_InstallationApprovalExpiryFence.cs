using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// A still-live lease must not extend the 24-hour approval authorization.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128560000_InstallationApprovalExpiryFence")]
public sealed class InstallationApprovalExpiryFence : Migration
{
    private const string Existing="a.actor_issuer=p_issuer AND a.actor_subject=p_subject";
    private const string Fenced="a.actor_issuer=p_issuer AND a.actor_subject=p_subject AND a.approved_at>clock_timestamp()-interval '24 hours' AND a.approved_at<=clock_timestamp()";
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ DECLARE definition text; updated text; BEGIN
          SELECT pg_get_functiondef('platform.get_installation_activation_approval(uuid,uuid,text,text)'::regprocedure) INTO definition;
          IF position($new${{Fenced}}$new$ IN definition)>0 OR position($old${{Existing}}$old$ IN definition)=0 THEN RAISE EXCEPTION 'activation approval function unexpected'; END IF;
          updated:=replace(definition,$old${{Existing}}$old$,$new${{Fenced}}$new$); EXECUTE updated;
        END $b$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'approval expiry downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_approvals IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; definition text; updated text; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations) OR EXISTS(SELECT FROM platform.installation_approvals) THEN RAISE EXCEPTION 'installation approval data exists; use a forward fix'; END IF;
          END LOOP;
          SELECT pg_get_functiondef('platform.get_installation_activation_approval(uuid,uuid,text,text)'::regprocedure) INTO definition;
          IF position($new${{Fenced}}$new$ IN definition)=0 THEN RAISE EXCEPTION 'activation approval fence unexpected'; END IF;
          updated:=replace(definition,$new${{Fenced}}$new$,$old${{Existing}}$old$); EXECUTE updated;
        END $b$;
        """);
}
