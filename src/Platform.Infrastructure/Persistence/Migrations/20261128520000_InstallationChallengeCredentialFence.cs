using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// The issuer and consumer already hold the installation/work locks from their
// activation proof. Retirement takes the same installation lock before the
// credential row, so neither operation can race through a stale stored state.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128520000_InstallationChallengeCredentialFence")]
public sealed class InstallationChallengeCredentialFence : Migration
{
    private const string Guard="""
          PERFORM c.operation_id FROM platform.installation_credential_intents c
            WHERE c.tenant_id=p_tenant AND c.installation_id=p_installation AND c.work_id=p_work
              AND c.approval_revision=p_approval AND c.generation_id=p_generation AND c.purpose='challenge'
              AND c.actor_issuer=p_issuer AND c.actor_subject=p_subject AND c.state='stored' AND c.vault_version=1 FOR SHARE;
          IF NOT FOUND THEN RETURN false; END IF;
          
""";
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ DECLARE signature text; definition text; updated text; marker text := 'v_now:=clock_timestamp();'; guard text := $guard${{Guard}}$guard$; BEGIN
          FOREACH signature IN ARRAY ARRAY[
            'platform.issue_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea)',
            'platform.consume_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea)'] LOOP
            SELECT pg_get_functiondef(to_regprocedure(signature)) INTO definition;
            IF definition IS NULL OR position(marker IN definition)=0 OR position(guard IN definition)>0 THEN RAISE EXCEPTION 'challenge function unexpected'; END IF;
            updated:=replace(definition,marker,guard||marker);
            EXECUTE updated;
          END LOOP;
        END $b$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'challenge fence downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_credential_intents,platform.installation_challenges IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; signature text; definition text; updated text; guard text := $guard${{Guard}}$guard$; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations) OR EXISTS(SELECT FROM platform.installation_credential_intents) OR EXISTS(SELECT FROM platform.installation_challenges) THEN
              RAISE EXCEPTION 'installation challenge data exists; use a forward fix'; END IF;
          END LOOP;
          FOREACH signature IN ARRAY ARRAY[
            'platform.issue_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea)',
            'platform.consume_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea)'] LOOP
            SELECT pg_get_functiondef(to_regprocedure(signature)) INTO definition;
            IF definition IS NULL OR position(guard IN definition)=0 THEN RAISE EXCEPTION 'challenge fence function unexpected'; END IF;
            updated:=replace(definition,guard,'');
            EXECUTE updated;
          END LOOP;
        END $b$;
        """);
}
