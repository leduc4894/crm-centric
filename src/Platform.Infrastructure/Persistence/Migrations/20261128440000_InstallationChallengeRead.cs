using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Ungranted evidence read. It neither verifies HMAC nor authorizes activation.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128440000_InstallationChallengeRead")]
public sealed class InstallationChallengeRead : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.get_installation_challenge(p_tenant uuid,p_installation uuid,p_work uuid,p_token bigint,p_issuer text,p_subject text,p_challenge uuid)
        RETURNS TABLE(issued_at bigint,expires_at bigint,now_at bigint,nonce_hash bytea,manifest_hash text,trust_revision bigint,approval_revision bigint,generation uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_hash text; v_trust bigint; v_approval bigint;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'challenge read requires read committed'; END IF;
          IF p_tenant IS NULL OR p_installation IS NULL OR p_work IS NULL OR p_token IS NULL OR p_issuer IS NULL OR p_subject IS NULL OR p_challenge IS NULL THEN RETURN; END IF;
          SELECT p.manifest_hash,p.trust_revision INTO v_hash,v_trust FROM platform.lock_installation_activation_proof(p_tenant,p_installation,p_issuer,p_subject) p;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT a.approval_revision INTO v_approval FROM platform.get_installation_activation_approval(p_tenant,p_installation,p_issuer,p_subject) a;
          IF NOT FOUND THEN RETURN; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.id=p_work AND w.installation_id=p_installation
            AND w.state='leased' AND w.claim_token=p_token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY SELECT floor(extract(epoch FROM c.issued_at))::bigint,floor(extract(epoch FROM c.expires_at))::bigint,
            floor(extract(epoch FROM clock_timestamp()))::bigint,c.nonce_hash,c.manifest_hash,c.trust_revision,c.approval_revision,c.generation
            FROM platform.installation_challenges c WHERE c.tenant_id=p_tenant AND c.id=p_challenge AND c.installation_id=p_installation
              AND c.work_id=p_work AND c.claim_token=p_token AND c.approval_revision=v_approval AND c.manifest_hash=v_hash AND c.trust_revision=v_trust
              AND c.consumed_at IS NULL AND c.issued_at<=clock_timestamp() AND c.expires_at>clock_timestamp() FOR UPDATE OF c;
        END $f$;
        REVOKE ALL ON FUNCTION platform.get_installation_challenge(uuid,uuid,uuid,bigint,text,text,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'challenge read downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations) THEN RAISE EXCEPTION 'installation data exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.get_installation_challenge(uuid,uuid,uuid,bigint,text,text,uuid);
        """);
}
