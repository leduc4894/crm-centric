using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Ungranted bookkeeping only. The trusted managed issuer must verify the
// signed target; a connector must consume, commit, resolve and pin the socket.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128530000_InstallationActivationPermits")]
public sealed class InstallationActivationPermits : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.installation_activation_permits (
          tenant_id uuid NOT NULL,id uuid NOT NULL,installation_id uuid NOT NULL,work_id uuid NOT NULL,claim_token bigint NOT NULL,
          actor_issuer text NOT NULL,actor_subject text NOT NULL,kind text NOT NULL CHECK(kind IN ('challenge','health')),
          origin text NOT NULL,target_hash bytea NOT NULL CHECK(octet_length(target_hash)=32),manifest_hash text NOT NULL,
          trust_revision bigint NOT NULL,policy_revision bigint NOT NULL,approval_revision bigint NOT NULL,generation_id uuid NOT NULL,
          correlation_id uuid NOT NULL,nonce_hash bytea NOT NULL CHECK(octet_length(nonce_hash)=32),
          issued_at timestamptz NOT NULL,expires_at timestamptz NOT NULL,consumed_at timestamptz,
          PRIMARY KEY(tenant_id,id), FOREIGN KEY(tenant_id,installation_id) REFERENCES platform.installations(tenant_id,id) ON DELETE RESTRICT,
          FOREIGN KEY(tenant_id,work_id) REFERENCES platform.installation_work(tenant_id,id) ON DELETE RESTRICT,
          FOREIGN KEY(policy_revision) REFERENCES platform.installation_egress_policy_history(revision) ON DELETE RESTRICT,
          CHECK(expires_at>issued_at AND expires_at<=issued_at+interval '5 seconds'),
          CHECK(consumed_at IS NULL OR (consumed_at>=issued_at AND consumed_at<=expires_at))
        );
        ALTER TABLE platform.installation_activation_permits ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_activation_permits FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_activation_permits_tenant ON platform.installation_activation_permits
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_activation_permits FROM PUBLIC;
        CREATE FUNCTION platform.issue_installation_activation_permit(t uuid,installation uuid,work uuid,token bigint,iss text,sub text,
          p_kind text,origin text,p_target_hash bytea,manifest_hash text,trust bigint,approval bigint,generation uuid,correlation uuid,nonce_hash bytea)
        RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_hash text; v_trust bigint; v_approval bigint; v_policy bigint; v_origins text[]; v_id uuid; v_now timestamptz;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR NOT platform.bootstrap_sensitive_logging_safe() OR t IS NULL OR installation IS NULL OR work IS NULL OR token IS NULL OR iss IS NULL OR sub IS NULL
            OR p_kind IS NULL OR p_kind NOT IN ('challenge','health') OR origin IS NULL OR p_target_hash IS NULL OR octet_length(p_target_hash)<>32
            OR manifest_hash IS NULL OR trust IS NULL OR approval IS NULL OR generation IS NULL OR correlation IS NULL OR nonce_hash IS NULL OR octet_length(nonce_hash)<>32 THEN RETURN NULL; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          SELECT p.manifest_hash,p.trust_revision INTO v_hash,v_trust FROM platform.lock_installation_activation_proof(t,installation,iss,sub) p;
          IF NOT FOUND OR v_hash<>manifest_hash OR v_trust<>trust THEN RETURN NULL; END IF;
          SELECT a.approval_revision INTO v_approval FROM platform.get_installation_activation_approval(t,installation,iss,sub) a;
          IF NOT FOUND OR v_approval<>approval THEN RETURN NULL; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=t AND w.id=work AND w.installation_id=installation
            AND w.state='leased' AND w.claim_token=token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN NULL; END IF;
          PERFORM c.operation_id FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.installation_id=installation AND c.work_id=work
            AND c.approval_revision=approval AND c.generation_id=generation AND c.purpose='challenge' AND c.actor_issuer=iss AND c.actor_subject=sub
            AND c.state='stored' AND c.vault_version=1 FOR SHARE;
          IF NOT FOUND THEN RETURN NULL; END IF;
          SELECT h.revision,h.allowed_origins INTO v_policy,v_origins FROM platform.installation_egress_policy_head h WHERE h.singleton AND h.allowed_origins IS NOT NULL FOR SHARE;
          IF NOT FOUND OR NOT(origin=ANY(v_origins)) THEN RETURN NULL; END IF;
          v_id:=gen_random_uuid(); v_now:=clock_timestamp();
          INSERT INTO platform.installation_activation_permits(tenant_id,id,installation_id,work_id,claim_token,actor_issuer,actor_subject,kind,origin,target_hash,manifest_hash,trust_revision,policy_revision,approval_revision,generation_id,correlation_id,nonce_hash,issued_at,expires_at)
            VALUES(t,v_id,installation,work,token,iss,sub,p_kind,origin,p_target_hash,manifest_hash,trust,v_policy,approval,generation,correlation,nonce_hash,v_now,v_now+interval '5 seconds');
          RETURN v_id;
        END $f$;
        CREATE FUNCTION platform.consume_installation_activation_permit(t uuid,installation uuid,permit uuid,work uuid,token bigint,iss text,sub text,p_kind text,p_target_hash bytea,correlation uuid,nonce bytea)
        RETURNS TABLE(remaining_micros bigint,private_networks text[]) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_hash text; v_trust bigint; v_approval bigint; v_policy bigint; v_current_policy bigint; v_origin text; v_expiry timestamptz; v_now timestamptz; v_networks text[]; v_remaining bigint;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR NOT platform.bootstrap_sensitive_logging_safe() OR t IS NULL OR installation IS NULL OR permit IS NULL OR work IS NULL OR token IS NULL OR iss IS NULL OR sub IS NULL
            OR p_kind IS NULL OR p_kind NOT IN ('challenge','health') OR p_target_hash IS NULL OR octet_length(p_target_hash)<>32 OR correlation IS NULL OR nonce IS NULL OR octet_length(nonce)<>32 THEN RETURN; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          SELECT p.manifest_hash,p.trust_revision INTO v_hash,v_trust FROM platform.lock_installation_activation_proof(t,installation,iss,sub) p;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT a.approval_revision INTO v_approval FROM platform.get_installation_activation_approval(t,installation,iss,sub) a;
          IF NOT FOUND THEN RETURN; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=t AND w.id=work AND w.installation_id=installation
            AND w.state='leased' AND w.claim_token=token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          PERFORM p.id FROM platform.installation_activation_permits p WHERE p.tenant_id=t AND p.id=permit FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          v_now:=clock_timestamp();
          UPDATE platform.installation_activation_permits p SET consumed_at=v_now
            WHERE p.tenant_id=t AND p.id=permit AND p.installation_id=installation AND p.work_id=work AND p.claim_token=token
              AND p.actor_issuer=iss AND p.actor_subject=sub AND p.kind=p_kind AND p.target_hash=p_target_hash AND p.correlation_id=correlation
              AND p.nonce_hash=sha256(nonce) AND p.manifest_hash=v_hash AND p.trust_revision=v_trust AND p.approval_revision=v_approval
              AND p.consumed_at IS NULL AND p.expires_at>v_now
              AND EXISTS(SELECT FROM platform.installation_credential_intents c WHERE c.tenant_id=t AND c.installation_id=installation AND c.work_id=work
                AND c.approval_revision=p.approval_revision AND c.generation_id=p.generation_id AND c.actor_issuer=iss AND c.actor_subject=sub AND c.state='stored' AND c.vault_version=1)
            RETURNING p.policy_revision,p.origin,p.expires_at INTO v_policy,v_origin,v_expiry;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT h.revision INTO v_current_policy FROM platform.installation_egress_policy_head h WHERE h.singleton AND v_origin=ANY(h.allowed_origins) FOR SHARE;
          IF NOT FOUND OR v_policy<>v_current_policy THEN RETURN; END IF;
          SELECT h.allowed_private_networks INTO v_networks FROM platform.installation_egress_policy_history h
            WHERE h.revision=v_policy AND v_origin=ANY(h.allowed_origins)
              AND h.profile_hash=sha256(convert_to(json_build_object('origins',h.allowed_origins,'privateNetworks',h.allowed_private_networks)::text,'UTF8'));
          IF NOT FOUND OR v_networks IS NULL THEN RETURN; END IF;
          v_remaining:=floor(extract(epoch FROM (v_expiry-clock_timestamp()))*1000000)::bigint;
          IF v_remaining<=0 OR v_remaining>5000000 THEN RETURN; END IF;
          RETURN QUERY SELECT v_remaining,v_networks;
        END $f$;
        REVOKE ALL ON FUNCTION platform.issue_installation_activation_permit(uuid,uuid,uuid,bigint,text,text,text,text,bytea,text,bigint,bigint,uuid,uuid,bytea),platform.consume_installation_activation_permit(uuid,uuid,uuid,uuid,bigint,text,text,text,bytea,uuid,bytea) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'activation permit downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_activation_permits IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_activation_permits) THEN RAISE EXCEPTION 'activation permits exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.issue_installation_activation_permit(uuid,uuid,uuid,bigint,text,text,text,text,bytea,text,bigint,bigint,uuid,uuid,bytea);
        DROP FUNCTION platform.consume_installation_activation_permit(uuid,uuid,uuid,uuid,bigint,text,text,text,bytea,uuid,bytea);
        DROP TABLE platform.installation_activation_permits;
        """);
}
