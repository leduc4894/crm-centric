using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Locks and checks the consumed health permit; only a trusted managed caller
// can verify the HTTPS body. No function here activates an installation.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128570000_InstallationHealthEvidence")]
public sealed class InstallationHealthEvidence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.guard_installation_health_evidence(t uuid,installation uuid,work uuid,token bigint,iss text,sub text,generation uuid,permit uuid,p_target_hash bytea)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_hash text; v_trust bigint; v_approval bigint; v_policy bigint; v_origin text; v_current_policy bigint;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR t IS NULL OR installation IS NULL OR work IS NULL OR token IS NULL
            OR iss IS NULL OR sub IS NULL OR generation IS NULL OR permit IS NULL OR p_target_hash IS NULL OR octet_length(p_target_hash)<>32 THEN RETURN false; END IF;
          SELECT p.manifest_hash,p.trust_revision INTO v_hash,v_trust FROM platform.lock_installation_activation_proof(t,installation,iss,sub) p;
          IF NOT FOUND THEN RETURN false; END IF;
          SELECT a.approval_revision INTO v_approval FROM platform.get_installation_activation_approval(t,installation,iss,sub) a;
          IF NOT FOUND THEN RETURN false; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=t AND w.id=work AND w.installation_id=installation
            AND w.state='leased' AND w.claim_token=token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          SELECT p.policy_revision,p.origin INTO v_policy,v_origin FROM platform.installation_activation_permits p
            WHERE p.tenant_id=t AND p.id=permit AND p.installation_id=installation AND p.work_id=work AND p.claim_token=token
              AND p.actor_issuer=iss AND p.actor_subject=sub AND p.kind='health' AND p.target_hash=p_target_hash
              AND p.manifest_hash=v_hash AND p.trust_revision=v_trust AND p.approval_revision=v_approval AND p.generation_id=generation
              AND p.consumed_at IS NOT NULL AND p.consumed_at<=clock_timestamp() AND p.consumed_at>clock_timestamp()-interval '5 seconds' FOR SHARE;
          IF NOT FOUND THEN RETURN false; END IF;
          SELECT h.revision INTO v_current_policy FROM platform.installation_egress_policy_head h WHERE h.singleton AND v_origin=ANY(h.allowed_origins) FOR SHARE;
          IF NOT FOUND OR v_current_policy<>v_policy THEN RETURN false; END IF;
          PERFORM c.operation_id FROM platform.installation_credential_intents c JOIN platform.installation_credential_deliveries d
            ON d.tenant_id=c.tenant_id AND d.operation_id=c.operation_id AND d.installation_id=c.installation_id AND d.work_id=c.work_id
              AND d.approval_revision=c.approval_revision AND d.generation_id=c.generation_id AND d.vault_version=c.vault_version
            WHERE c.tenant_id=t AND c.installation_id=installation AND c.work_id=work AND c.approval_revision=v_approval
              AND c.generation_id=generation AND c.actor_issuer=iss AND c.actor_subject=sub AND d.actor_issuer=iss AND d.actor_subject=sub
              AND c.state='stored' AND c.vault_version=1 FOR SHARE OF c,d;
          RETURN FOUND;
        END $f$;
        REVOKE ALL ON FUNCTION platform.guard_installation_health_evidence(uuid,uuid,uuid,bigint,text,text,uuid,uuid,bytea) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'health guard downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_activation_permits IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations) OR EXISTS(SELECT FROM platform.installation_activation_permits) THEN RAISE EXCEPTION 'health guard data exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.guard_installation_health_evidence(uuid,uuid,uuid,bigint,text,text,uuid,uuid,bytea);
        """);
}
