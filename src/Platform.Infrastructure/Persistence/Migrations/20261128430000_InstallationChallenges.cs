using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Ungranted bookkeeping only. A trusted caller must reverify the current
// signed proof and bind generation to a real provider before any effect.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128430000_InstallationChallenges")]
public sealed class InstallationChallenges : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.installation_challenges (
          tenant_id uuid NOT NULL,id uuid NOT NULL,installation_id uuid NOT NULL,work_id uuid NOT NULL,claim_token bigint NOT NULL,
          approval_revision bigint NOT NULL,manifest_hash text NOT NULL,trust_revision bigint NOT NULL,generation uuid NOT NULL,
          nonce_hash bytea NOT NULL CHECK(octet_length(nonce_hash)=32),issued_at timestamptz NOT NULL,expires_at timestamptz NOT NULL,consumed_at timestamptz,
          PRIMARY KEY(tenant_id,id),UNIQUE(tenant_id,installation_id,nonce_hash),
          FOREIGN KEY(tenant_id,installation_id,approval_revision) REFERENCES platform.installation_approvals(tenant_id,installation_id,approval_revision) ON DELETE RESTRICT,
          FOREIGN KEY(tenant_id,work_id) REFERENCES platform.installation_work(tenant_id,id) ON DELETE RESTRICT,
          CHECK(expires_at>issued_at AND expires_at<=issued_at+interval '120 seconds'),
          CHECK(consumed_at IS NULL OR (consumed_at>=issued_at AND consumed_at<expires_at))
        );
        ALTER TABLE platform.installation_challenges ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_challenges FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_challenges_tenant ON platform.installation_challenges
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_challenges FROM PUBLIC;
        CREATE FUNCTION platform.issue_installation_challenge(p_tenant uuid,p_installation uuid,p_work uuid,p_token bigint,p_issuer text,p_subject text,
          p_approval bigint,p_trust bigint,p_generation uuid,p_challenge uuid,p_nonce_hash bytea)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_hash text; v_trust bigint; v_approval bigint; v_now timestamptz;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'challenge issue requires read committed'; END IF;
          IF p_tenant IS NULL OR p_installation IS NULL OR p_work IS NULL OR p_token IS NULL OR p_issuer IS NULL OR p_subject IS NULL OR p_approval IS NULL OR p_trust IS NULL
            OR p_generation IS NULL OR p_generation='00000000-0000-0000-0000-000000000000'::uuid OR p_challenge IS NULL OR p_challenge='00000000-0000-0000-0000-000000000000'::uuid
            OR p_nonce_hash IS NULL OR octet_length(p_nonce_hash)<>32 THEN RETURN false; END IF;
          SELECT p.manifest_hash,p.trust_revision INTO v_hash,v_trust FROM platform.lock_installation_activation_proof(p_tenant,p_installation,p_issuer,p_subject) p;
          IF NOT FOUND OR v_trust<>p_trust THEN RETURN false; END IF;
          SELECT a.approval_revision INTO v_approval FROM platform.get_installation_activation_approval(p_tenant,p_installation,p_issuer,p_subject) a;
          IF NOT FOUND OR v_approval<>p_approval THEN RETURN false; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.id=p_work AND w.installation_id=p_installation
            AND w.state='leased' AND w.claim_token=p_token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          v_now:=clock_timestamp();
          INSERT INTO platform.installation_challenges(tenant_id,id,installation_id,work_id,claim_token,approval_revision,manifest_hash,trust_revision,generation,nonce_hash,issued_at,expires_at)
            VALUES(p_tenant,p_challenge,p_installation,p_work,p_token,p_approval,v_hash,p_trust,p_generation,p_nonce_hash,v_now,v_now+interval '120 seconds') ON CONFLICT DO NOTHING;
          RETURN FOUND;
        END $f$;
        CREATE FUNCTION platform.consume_installation_challenge(p_tenant uuid,p_installation uuid,p_work uuid,p_token bigint,p_issuer text,p_subject text,
          p_approval bigint,p_trust bigint,p_generation uuid,p_challenge uuid,p_nonce_hash bytea)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_hash text; v_trust bigint; v_approval bigint; v_now timestamptz;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'challenge consumption requires read committed'; END IF;
          IF p_tenant IS NULL OR p_installation IS NULL OR p_work IS NULL OR p_token IS NULL OR p_issuer IS NULL OR p_subject IS NULL OR p_approval IS NULL OR p_trust IS NULL OR p_generation IS NULL OR p_challenge IS NULL OR p_nonce_hash IS NULL OR octet_length(p_nonce_hash)<>32 THEN RETURN false; END IF;
          SELECT p.manifest_hash,p.trust_revision INTO v_hash,v_trust FROM platform.lock_installation_activation_proof(p_tenant,p_installation,p_issuer,p_subject) p;
          IF NOT FOUND OR v_trust<>p_trust THEN RETURN false; END IF;
          SELECT a.approval_revision INTO v_approval FROM platform.get_installation_activation_approval(p_tenant,p_installation,p_issuer,p_subject) a;
          IF NOT FOUND OR v_approval<>p_approval THEN RETURN false; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.id=p_work AND w.installation_id=p_installation
            AND w.state='leased' AND w.claim_token=p_token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          v_now:=clock_timestamp();
          UPDATE platform.installation_challenges c SET consumed_at=v_now WHERE c.tenant_id=p_tenant AND c.id=p_challenge AND c.installation_id=p_installation
            AND c.work_id=p_work AND c.claim_token=p_token AND c.approval_revision=p_approval AND c.manifest_hash=v_hash AND c.trust_revision=p_trust
            AND c.generation=p_generation AND c.nonce_hash=p_nonce_hash AND c.consumed_at IS NULL AND c.issued_at<=v_now AND c.expires_at>v_now;
          RETURN FOUND;
        END $f$;
        REVOKE ALL ON FUNCTION platform.issue_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea),platform.consume_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'challenge downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_challenges IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations) OR EXISTS(SELECT FROM platform.installation_challenges) THEN RAISE EXCEPTION 'installation challenge data exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.consume_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea);
        DROP FUNCTION platform.issue_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea);
        DROP TABLE platform.installation_challenges;
        """);
}
