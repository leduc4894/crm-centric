using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128490000_InstallationCredentialIntentRead")]
public sealed class InstallationCredentialIntentRead : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.get_installation_credential_intent(p_tenant uuid,p_installation uuid,p_work uuid,p_token bigint,p_issuer text,p_subject text)
        RETURNS TABLE(operation_id uuid,generation_id uuid,approval_revision bigint,binding_fingerprint text,state text,vault_version bigint,correlation_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_approval bigint;
        BEGIN
          IF p_tenant IS NULL OR p_installation IS NULL OR p_work IS NULL OR p_token IS NULL OR p_issuer IS NULL OR p_subject IS NULL
            OR current_setting('transaction_isolation')<>'read committed' THEN RETURN; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT a.approval_revision INTO v_approval FROM platform.get_installation_activation_approval(p_tenant,p_installation,p_issuer,p_subject) a;
          IF NOT FOUND THEN RETURN; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.id=p_work AND w.installation_id=p_installation
            AND w.state='leased' AND w.claim_token=p_token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY SELECT x.operation_id,x.generation_id,x.approval_revision,x.binding_fingerprint,x.state,x.vault_version,x.correlation_id
            FROM platform.installation_credential_intents x WHERE x.tenant_id=p_tenant AND x.installation_id=p_installation
              AND x.work_id=p_work AND x.approval_revision=v_approval AND x.purpose='challenge'
              AND x.actor_issuer=p_issuer AND x.actor_subject=p_subject;
        END $f$;
        REVOKE ALL ON FUNCTION platform.get_installation_credential_intent(uuid,uuid,uuid,bigint,text,text) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION platform.get_installation_credential_intent(uuid,uuid,uuid,bigint,text,text);
        """);
}
