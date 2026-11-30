using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201000300_DelegatedResponseInspection")]
public sealed class DelegatedResponseInspection : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.activation_challenge_delegations ADD COLUMN verify_response boolean NOT NULL DEFAULT false;
        CREATE FUNCTION platform.inspect_delegated_challenge_response(ticket uuid,capability bytea,cert bytea,challenge uuid,nonce_digest bytea)
        RETURNS TABLE(operation uuid,generation uuid,fingerprint text,provider_pin text,module text,installation uuid,manifest text,
          issued_at bigint,expires_at bigint,now_at bigint,remaining_micros bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE d platform.activation_challenge_delegations; p record; b record; observed timestamptz; deadline timestamptz;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR NOT platform.bootstrap_sensitive_logging_safe()
            OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' THEN RETURN; END IF;
          SELECT g.* INTO d FROM platform.activation_challenge_delegations g JOIN pg_roles r ON r.oid=g.login_oid AND r.rolname=g.login_name
            WHERE g.id=ticket AND g.verify_response AND g.issued=challenge AND g.peer=cert AND g.capability_hash=sha256(capability)
              AND g.expires_at>clock_timestamp() AND r.rolname=session_user AND r.rolcanlogin AND NOT r.rolsuper AND NOT r.rolbypassrls FOR SHARE OF g;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT * INTO p FROM platform.lock_challenge_delegation_proof(d.tenant_id,d.installation_id,d.work_id,d.lease,d.actor_issuer,d.actor_subject,d.generation);
          IF NOT FOUND OR p.evidence<>d.evidence_hash THEN RETURN; END IF;
          SELECT c.issued_at AS issued,c.expires_at AS expires,k.operation_id,k.binding_fingerprint,k.vault_provider_pin,w.lease_until,a.approved_at
            INTO b FROM platform.installation_challenges c
            JOIN platform.installation_work w ON (w.tenant_id,w.installation_id,w.id,w.claim_token)=(c.tenant_id,c.installation_id,c.work_id,c.claim_token)
            JOIN platform.installation_approvals a ON (a.tenant_id,a.installation_id,a.approval_revision)=(c.tenant_id,c.installation_id,c.approval_revision)
            JOIN platform.installation_credential_intents k ON (k.tenant_id,k.installation_id,k.work_id,k.generation_id,k.approval_revision)=
               (c.tenant_id,c.installation_id,c.work_id,c.generation,c.approval_revision)
            WHERE c.tenant_id=d.tenant_id AND c.installation_id=d.installation_id AND c.work_id=d.work_id AND c.claim_token=d.lease AND c.id=d.issued
              AND c.generation=d.generation AND c.nonce_hash=nonce_digest AND c.manifest_hash=p.manifest AND c.approval_revision=p.approval
              AND c.trust_revision=p.trust AND c.consumed_at IS NULL AND w.state='leased' AND k.purpose='challenge' AND k.state='stored'
              AND k.vault_version=1 AND k.vault_provider_pin IS NOT NULL AND k.actor_issuer=d.actor_issuer AND k.actor_subject=d.actor_subject
            FOR SHARE OF c,w,a,k;
          IF NOT FOUND THEN RETURN; END IF;
          observed:=clock_timestamp();
          deadline:=least(d.expires_at,b.expires,b.lease_until,b.approved_at+interval '24 hours');
          IF observed>=deadline OR observed<b.issued OR observed<b.approved_at THEN RETURN; END IF;
          RETURN QUERY SELECT b.operation_id,d.generation,b.binding_fingerprint,b.vault_provider_pin,p.module,d.installation_id,p.manifest,
            floor(extract(epoch FROM b.issued))::bigint,floor(extract(epoch FROM b.expires))::bigint,floor(extract(epoch FROM observed))::bigint,
            floor(extract(epoch FROM (deadline-observed))*1000000)::bigint;
        END $f$;
        REVOKE ALL ON FUNCTION platform.inspect_delegated_challenge_response(uuid,bytea,bytea,uuid,bytea) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.activation_challenge_delegations IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN IF EXISTS(SELECT FROM platform.activation_challenge_delegations WHERE verify_response) THEN RAISE EXCEPTION 'response delegation exists; use a forward fix'; END IF; END $b$;
        DROP FUNCTION platform.inspect_delegated_challenge_response(uuid,bytea,bytea,uuid,bytea);
        ALTER TABLE platform.activation_challenge_delegations DROP COLUMN verify_response;
        """);
}
