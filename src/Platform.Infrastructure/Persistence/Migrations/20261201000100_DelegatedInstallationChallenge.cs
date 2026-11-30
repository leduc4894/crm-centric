using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201000100_DelegatedInstallationChallenge")]
public sealed class DelegatedInstallationChallenge : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.activation_challenge_delegations (
            id uuid PRIMARY KEY, tenant_id uuid NOT NULL, installation_id uuid NOT NULL, work_id uuid NOT NULL,
            lease bigint NOT NULL, generation uuid NOT NULL, actor_issuer text NOT NULL, actor_subject text NOT NULL,
            login_oid oid NOT NULL, login_name name NOT NULL, peer bytea NOT NULL CHECK(octet_length(peer)=32),
            capability_hash bytea NOT NULL CHECK(octet_length(capability_hash)=32),
            evidence_hash bytea NOT NULL CHECK(octet_length(evidence_hash)=32), expires_at timestamptz NOT NULL,
            issued uuid, FOREIGN KEY (tenant_id,installation_id) REFERENCES platform.installations(tenant_id,id)
        );
        REVOKE ALL ON platform.activation_challenge_delegations FROM PUBLIC;
        CREATE FUNCTION platform.lock_challenge_delegation_proof(t uuid,i uuid,w uuid,lease bigint,iss text,sub text,g uuid)
        RETURNS TABLE(evidence bytea,module text,manifest text,approval bigint,trust bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE p record; a record; extra record;
        BEGIN
          SELECT * INTO p FROM platform.lock_installation_activation_proof(t,i,iss,sub);
          IF NOT FOUND THEN RETURN; END IF;
          SELECT * INTO a FROM platform.get_installation_activation_approval(t,i,iss,sub);
          IF NOT FOUND OR a.manifest_hash<>p.manifest_hash THEN RETURN; END IF;
          SELECT h.snapshot AS publisher,h.revision AS revision,c.operation_id,c.binding_fingerprint,c.vault_provider_pin,
                 d.receiver_origin,e.revision AS egress,e.allowed_origins,m.id AS actor_membership,m.version AS actor_version,m.role AS actor_role INTO extra
            FROM platform.installation_work x
            JOIN platform.installation_credential_intents c ON (c.tenant_id,c.installation_id,c.work_id)=(x.tenant_id,x.installation_id,x.id)
            JOIN platform.installation_credential_deliveries d ON (d.tenant_id,d.installation_id,d.work_id,d.generation_id,d.operation_id,d.approval_revision)
              =(c.tenant_id,c.installation_id,c.work_id,c.generation_id,c.operation_id,c.approval_revision)
            JOIN platform.memberships m ON m.tenant_id=c.tenant_id AND m.issuer=iss AND m.subject=sub AND m.status='active'
            JOIN platform.installation_trust_head h ON h.singleton AND h.revision=p.trust_revision AND h.snapshot IS NOT NULL
            JOIN platform.installation_egress_policy_head e ON e.singleton AND d.receiver_origin=ANY(e.allowed_origins)
            WHERE x.tenant_id=t AND x.installation_id=i AND x.id=w AND x.state='leased' AND x.claim_token=lease AND x.lease_until>clock_timestamp()
              AND c.generation_id=g AND c.purpose='challenge' AND c.approval_revision=a.approval_revision AND c.actor_issuer=iss AND c.actor_subject=sub
              AND c.state='stored' AND c.vault_version=1 AND c.vault_provider_pin IS NOT NULL AND d.vault_version=1 AND d.actor_issuer=iss AND d.actor_subject=sub
            FOR SHARE OF x,c,d,h,e,m;
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY SELECT sha256(convert_to(jsonb_build_array(to_jsonb(p),to_jsonb(a),to_jsonb(extra))::text,'UTF8')),
                 p.module_id,p.manifest_hash,a.approval_revision,p.trust_revision;
        END $f$;
        REVOKE ALL ON FUNCTION platform.lock_challenge_delegation_proof(uuid,uuid,uuid,bigint,text,text,uuid) FROM PUBLIC;
        CREATE FUNCTION platform.issue_delegated_installation_challenge(ticket uuid,capability bytea,cert bytea,challenge uuid,nonce_hash bytea)
        RETURNS TABLE(module text,installation uuid,manifest text,issued_at bigint,expires_at bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE d platform.activation_challenge_delegations; p record; observed record;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR NOT platform.bootstrap_sensitive_logging_safe() OR octet_length(capability)<>32 OR octet_length(cert)<>32 OR octet_length(nonce_hash)<>32 THEN RETURN; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          SELECT g.* INTO d FROM platform.activation_challenge_delegations g JOIN pg_roles r ON r.oid=g.login_oid AND r.rolname=g.login_name
            WHERE g.id=ticket AND g.peer=cert AND g.capability_hash=sha256(capability) AND g.expires_at>clock_timestamp() AND g.issued IS NULL
              AND r.rolname=session_user AND r.rolcanlogin AND NOT r.rolsuper AND NOT r.rolbypassrls FOR UPDATE OF g;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT * INTO p FROM platform.lock_challenge_delegation_proof(d.tenant_id,d.installation_id,d.work_id,d.lease,d.actor_issuer,d.actor_subject,d.generation);
          IF NOT FOUND OR p.evidence<>d.evidence_hash THEN RETURN; END IF;
          IF NOT platform.issue_installation_challenge(d.tenant_id,d.installation_id,d.work_id,d.lease,d.actor_issuer,d.actor_subject,
              p.approval,p.trust,d.generation,challenge,nonce_hash) THEN RETURN; END IF;
          SELECT * INTO observed FROM platform.get_installation_challenge(d.tenant_id,d.installation_id,d.work_id,d.lease,d.actor_issuer,d.actor_subject,challenge);
          IF NOT FOUND OR observed.nonce_hash<>nonce_hash OR observed.generation<>d.generation OR observed.trust_revision<>p.trust
             OR observed.approval_revision<>p.approval OR observed.manifest_hash<>p.manifest OR d.expires_at<=clock_timestamp() THEN
            RAISE EXCEPTION 'INSTALL_CHALLENGE_DELEGATION_EXPIRED'; END IF;
          UPDATE platform.activation_challenge_delegations SET issued=challenge WHERE id=ticket;
          RETURN QUERY SELECT p.module,d.installation_id,p.manifest,observed.issued_at,observed.expires_at;
        END $f$;
        REVOKE ALL ON FUNCTION platform.issue_delegated_installation_challenge(uuid,bytea,bytea,uuid,bytea) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.activation_challenge_delegations IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN IF EXISTS(SELECT FROM platform.activation_challenge_delegations) THEN RAISE EXCEPTION 'challenge delegation exists; use a forward fix'; END IF; END $b$;
        DROP FUNCTION platform.issue_delegated_installation_challenge(uuid,bytea,bytea,uuid,bytea);
        DROP FUNCTION platform.lock_challenge_delegation_proof(uuid,uuid,uuid,bigint,text,text,uuid);
        DROP TABLE platform.activation_challenge_delegations;
        """);
}
