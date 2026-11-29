using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Challenge and egress operations may use only a confirmed exact delivery.
// These functions remain ungranted; confirmation is an operator attestation,
// not a substitute for independent receiver/issuer enforcement.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128550000_InstallationDeliveryFence")]
public sealed class InstallationDeliveryFence : Migration
{
    private const string ChallengeGuard="""
          PERFORM d.operation_id FROM platform.installation_credential_deliveries d
            WHERE d.tenant_id=p_tenant AND d.installation_id=p_installation AND d.work_id=p_work
              AND d.approval_revision=p_approval AND d.generation_id=p_generation AND d.actor_issuer=p_issuer AND d.actor_subject=p_subject AND d.vault_version=1 FOR SHARE;
          IF NOT FOUND THEN RETURN false; END IF;
          
""";
    private const string IssueGuard="""
          PERFORM d.operation_id FROM platform.installation_credential_deliveries d
            WHERE d.tenant_id=t AND d.installation_id=installation AND d.work_id=work AND d.approval_revision=approval
              AND d.generation_id=generation AND d.actor_issuer=iss AND d.actor_subject=sub AND d.vault_version=1 FOR SHARE;
          IF NOT FOUND THEN RETURN NULL; END IF;
          
""";
    private const string ConsumeGuard="""
          PERFORM d.operation_id FROM platform.installation_credential_deliveries d JOIN platform.installation_activation_permits p
            ON p.tenant_id=d.tenant_id AND p.installation_id=d.installation_id AND p.work_id=d.work_id
              AND p.approval_revision=d.approval_revision AND p.generation_id=d.generation_id
            WHERE p.tenant_id=t AND p.id=permit AND d.actor_issuer=iss AND d.actor_subject=sub AND d.vault_version=1 FOR SHARE OF d;
          IF NOT FOUND THEN RETURN; END IF;
          
""";
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ DECLARE signature text; definition text; updated text; guard text; marker text := 'v_now:=clock_timestamp();'; BEGIN
          FOREACH signature IN ARRAY ARRAY[
            'platform.issue_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea)',
            'platform.consume_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea)',
            'platform.issue_installation_activation_permit(uuid,uuid,uuid,bigint,text,text,text,text,bytea,text,bigint,bigint,uuid,uuid,bytea)',
            'platform.consume_installation_activation_permit(uuid,uuid,uuid,uuid,bigint,text,text,text,bytea,uuid,bytea)'] LOOP
            guard:=CASE WHEN signature LIKE 'platform.issue_installation_activation_permit%' THEN $issue${{IssueGuard}}$issue$
              WHEN signature LIKE 'platform.consume_installation_activation_permit%' THEN $consume${{ConsumeGuard}}$consume$ ELSE $challenge${{ChallengeGuard}}$challenge$ END;
            SELECT pg_get_functiondef(to_regprocedure(signature)) INTO definition;
            IF definition IS NULL OR position(marker IN definition)=0 OR position(guard IN definition)>0 THEN RAISE EXCEPTION 'delivery fence function unexpected'; END IF;
            updated:=replace(definition,marker,guard||marker); EXECUTE updated;
          END LOOP;
        END $b$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'delivery fence downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_credential_deliveries,platform.installation_challenges,platform.installation_activation_permits IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; signature text; definition text; updated text; guard text; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations) OR EXISTS(SELECT FROM platform.installation_credential_deliveries) OR EXISTS(SELECT FROM platform.installation_challenges) OR EXISTS(SELECT FROM platform.installation_activation_permits) THEN
              RAISE EXCEPTION 'delivery fence data exists; use a forward fix'; END IF;
          END LOOP;
          FOREACH signature IN ARRAY ARRAY[
            'platform.issue_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea)',
            'platform.consume_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea)',
            'platform.issue_installation_activation_permit(uuid,uuid,uuid,bigint,text,text,text,text,bytea,text,bigint,bigint,uuid,uuid,bytea)',
            'platform.consume_installation_activation_permit(uuid,uuid,uuid,uuid,bigint,text,text,text,bytea,uuid,bytea)'] LOOP
            guard:=CASE WHEN signature LIKE 'platform.issue_installation_activation_permit%' THEN $issue${{IssueGuard}}$issue$
              WHEN signature LIKE 'platform.consume_installation_activation_permit%' THEN $consume${{ConsumeGuard}}$consume$ ELSE $challenge${{ChallengeGuard}}$challenge$ END;
            SELECT pg_get_functiondef(to_regprocedure(signature)) INTO definition;
            IF definition IS NULL OR position(guard IN definition)=0 THEN RAISE EXCEPTION 'delivery fence function unexpected'; END IF;
            updated:=replace(definition,guard,''); EXECUTE updated;
          END LOOP;
        END $b$;
        """);
}
