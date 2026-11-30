using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261130880000_ActivatingCancellation")]
public sealed class ActivatingCancellation : Migration
{
    private const string Disable = "platform.begin_installation_disable(uuid,uuid,text,text,bigint,uuid)";
    private const string Uninstall = "platform.request_installation_uninstall(uuid,uuid,text,text,bigint,uuid)";
    private const string ActiveGuard = "IF v_phase NOT IN ('active','degraded') OR v_approval IS NULL OR v_generation IS NULL THEN RETURN 'conflict'; END IF;";
    private const string PreparationGuard = """
        IF v_phase='activating' AND v_generation IS NULL AND v_approval=v_revision-1 THEN
          SELECT c.generation_id INTO v_generation FROM platform.installation_credential_intents c
            WHERE c.tenant_id=t AND c.installation_id=installation AND c.approval_revision=v_approval AND c.purpose='challenge';
          IF NOT FOUND THEN RETURN 'conflict'; END IF;
        ELSIF v_phase NOT IN ('active','degraded') OR v_approval IS NULL OR v_generation IS NULL THEN RETURN 'conflict'; END IF;
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE platform.installation_disable_intents
              ADD COLUMN preparation_cancellation boolean NOT NULL DEFAULT false,
              ADD CONSTRAINT preparation_cancellation_pending CHECK (NOT preparation_cancellation OR state='pending');
            """);
        ChangeFunctions(migrationBuilder, upgrade:true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            LOCK TABLE platform.installations,platform.installation_disable_intents IN ACCESS EXCLUSIVE MODE;
            DO $guard$ DECLARE t record; BEGIN
              IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'cancellation downgrade requires read committed'; END IF;
              FOR t IN SELECT id FROM platform.tenants LOOP
                PERFORM set_config('crm.tenant_id',t.id::text,true);
                IF EXISTS(SELECT FROM platform.installation_disable_intents WHERE preparation_cancellation) THEN
                  RAISE EXCEPTION 'preparation cancellation exists; use a forward fix';
                END IF;
              END LOOP;
            END $guard$;
            """);
        ChangeFunctions(migrationBuilder, upgrade:false);
        migrationBuilder.Sql("ALTER TABLE platform.installation_disable_intents DROP COLUMN preparation_cancellation;");
    }

    private static void ChangeFunctions(MigrationBuilder migrationBuilder, bool upgrade)
    {
        Replace(Disable, "OR t IS NULL OR installation IS NULL", "OR t IS DISTINCT FROM NULLIF(current_setting('crm.tenant_id',true),'')::uuid OR t IS NULL OR installation IS NULL");
        Replace(Disable, ActiveGuard, PreparationGuard);
        Replace(Disable, "d.generation_id=v_generation AND d.approval_revision=v_approval",
            "(d.generation_id=v_generation OR (d.preparation_cancellation AND v_generation IS NULL)) AND d.approval_revision=v_approval");
        Replace(Disable, "requested_revision,actor_issuer,actor_subject,correlation_id)",
            "requested_revision,actor_issuer,actor_subject,correlation_id,preparation_cancellation)");
        Replace(Disable, "v_generation,requested,iss,sub,correlation);", "v_generation,requested,iss,sub,correlation,v_phase='activating');");
        Replace(Uninstall, "IF v_phase NOT IN ('active','degraded') THEN RETURN 'remediation';",
            "IF v_phase NOT IN ('active','degraded','activating') THEN RETURN 'remediation';");
        Replace(Uninstall, "IF v_result<>'pending' THEN RETURN v_result;",
            "IF v_result='conflict' AND v_phase='activating' THEN RETURN 'remediation'; END IF; IF v_result<>'pending' THEN RETURN v_result;");

        void Replace(string signature, string previous, string next)
        {
            var (before,after)=upgrade ? (previous,next) : (next,previous);
            migrationBuilder.Sql($$"""
                DO $patch$ DECLARE definition text; BEGIN
                  definition:=pg_get_functiondef('{{signature}}'::regprocedure);
                  IF cardinality(string_to_array(definition,$before${{before}}$before$))<>2 THEN
                    RAISE EXCEPTION 'unexpected cancellation function definition';
                  END IF;
                  EXECUTE replace(definition,$before${{before}}$before$,$after${{after}}$after$);
                END $patch$;
                """);
        }
    }
}
