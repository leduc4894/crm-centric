using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201000500_DelegatedChallengeEgress")]
public sealed class DelegatedChallengeEgress : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.activation_challenge_delegations
          ADD COLUMN send_challenge boolean NOT NULL DEFAULT false,
          ADD COLUMN challenge_egress_permit uuid;
        CREATE FUNCTION platform.guard_challenge_egress() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          IF (NEW.send_challenge AND NOT OLD.send_challenge) OR
             (OLD.challenge_egress_permit IS NOT NULL AND OLD.challenge_egress_permit IS DISTINCT FROM NEW.challenge_egress_permit)
          THEN RAISE EXCEPTION 'fresh challenge egress enrollment required'; END IF;
          RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION platform.guard_challenge_egress() FROM PUBLIC;
        CREATE TRIGGER guard_challenge_egress BEFORE UPDATE ON platform.activation_challenge_delegations
          FOR EACH ROW EXECUTE FUNCTION platform.guard_challenge_egress();
        ALTER TABLE platform.activation_challenge_delegations ENABLE ALWAYS TRIGGER guard_challenge_egress;
        CREATE FUNCTION platform.claim_delegated_challenge_egress(ticket uuid,capability bytea,cert bytea,challenge uuid,nonce_digest bytea,target text,permit_nonce bytea)
        RETURNS TABLE(module text,installation uuid,manifest text,issued_at bigint,expires_at bigint,remaining_micros bigint,private_networks text[])
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE d platform.activation_challenge_delegations; p record; c record; used record; permit uuid; target_hash bytea;
        BEGIN
          IF octet_length(permit_nonce) IS DISTINCT FROM 32 THEN RETURN; END IF;
          SELECT g.* INTO d FROM platform.activation_challenge_delegations g
            WHERE g.id=ticket AND g.login_name=session_user AND g.send_challenge AND g.verify_response AND g.issued=challenge
              AND g.peer=cert AND g.capability_hash=sha256(capability) AND g.challenge_egress_permit IS NULL FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT * INTO p FROM platform.inspect_delegated_challenge_response(ticket,capability,cert,challenge,nonce_digest);
          IF NOT FOUND THEN RETURN; END IF;
          SELECT k.receiver_origin,h.trust_revision,h.approval_revision INTO c FROM platform.installation_credential_deliveries k
            JOIN platform.installation_challenges h ON (h.tenant_id,h.installation_id,h.work_id,h.generation)=(k.tenant_id,k.installation_id,k.work_id,k.generation_id)
            WHERE k.tenant_id=d.tenant_id AND k.installation_id=d.installation_id AND k.work_id=d.work_id AND k.generation_id=d.generation
              AND k.operation_id=p.operation AND h.id=challenge AND h.claim_token=d.lease
              AND target=k.receiver_origin||'/.well-known/crm-installation-challenge' FOR SHARE OF k,h;
          IF NOT FOUND THEN RETURN; END IF;
          target_hash:=sha256(convert_to(target,'UTF8'));
          permit:=platform.issue_installation_activation_permit(d.tenant_id,d.installation_id,d.work_id,d.lease,d.actor_issuer,d.actor_subject,
            'challenge',c.receiver_origin,target_hash,p.manifest,c.trust_revision,c.approval_revision,d.generation,d.id,sha256(permit_nonce));
          IF permit IS NULL THEN RETURN; END IF;
          SELECT * INTO used FROM platform.consume_installation_activation_permit(d.tenant_id,d.installation_id,permit,d.work_id,d.lease,
            d.actor_issuer,d.actor_subject,'challenge',target_hash,d.id,permit_nonce);
          IF NOT FOUND THEN RAISE EXCEPTION 'delegated challenge egress denied' USING ERRCODE='23514'; END IF;
          UPDATE platform.activation_challenge_delegations SET challenge_egress_permit=permit WHERE id=d.id;
          RETURN QUERY SELECT p.module,p.installation,p.manifest,p.issued_at,p.expires_at,least(p.remaining_micros,used.remaining_micros),used.private_networks;
        END $f$;
        REVOKE ALL ON FUNCTION platform.claim_delegated_challenge_egress(uuid,bytea,bytea,uuid,bytea,text,bytea) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.activation_challenge_delegations IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN IF EXISTS(SELECT FROM platform.activation_challenge_delegations WHERE send_challenge OR challenge_egress_permit IS NOT NULL)
          THEN RAISE EXCEPTION 'challenge egress enrollment exists; use forward fix'; END IF; END $b$;
        DROP FUNCTION platform.claim_delegated_challenge_egress(uuid,bytea,bytea,uuid,bytea,text,bytea);
        DROP TRIGGER guard_challenge_egress ON platform.activation_challenge_delegations;
        DROP FUNCTION platform.guard_challenge_egress();
        ALTER TABLE platform.activation_challenge_delegations DROP COLUMN challenge_egress_permit,DROP COLUMN send_challenge;
        """);
}
