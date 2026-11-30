using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201000600_DelegatedHealthEgress")]
public sealed class DelegatedHealthEgress : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.activation_challenge_delegations ADD COLUMN health_origin text, ADD COLUMN health_target_hash bytea,
          ADD COLUMN health_egress_permit uuid,
          ADD CONSTRAINT health_target_complete CHECK ((health_origin IS NULL)=(health_target_hash IS NULL) AND octet_length(health_target_hash)=32);
        CREATE FUNCTION platform.guard_delegated_health() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $f$
        BEGIN
          IF (NEW.health_origin IS NOT NULL AND (NEW.health_origin,NEW.health_target_hash) IS DISTINCT FROM (OLD.health_origin,OLD.health_target_hash))
             OR (OLD.health_egress_permit IS NOT NULL AND NEW.health_egress_permit IS DISTINCT FROM OLD.health_egress_permit)
          THEN RAISE check_violation USING MESSAGE='INSTALL_HEALTH_NEW_DELEGATION_REQUIRED',CONSTRAINT='delegated_health_regrant'; END IF;
          RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION platform.guard_delegated_health() FROM PUBLIC;
        CREATE TRIGGER guard_delegated_health BEFORE UPDATE ON platform.activation_challenge_delegations
          FOR EACH ROW EXECUTE FUNCTION platform.guard_delegated_health();
        ALTER TABLE platform.activation_challenge_delegations ENABLE ALWAYS TRIGGER guard_delegated_health;
        CREATE FUNCTION platform.claim_delegated_health_egress(ticket uuid,capability bytea,cert bytea,challenge uuid,nonce_digest bytea,target text,permit_nonce bytea)
        RETURNS TABLE(module text,installation uuid,manifest text,issued_at bigint,expires_at bigint,remaining_micros bigint,private_networks text[])
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE d platform.activation_challenge_delegations; p record; c record; used record; permit uuid;
        BEGIN
          IF octet_length(permit_nonce) IS DISTINCT FROM 32 THEN RETURN; END IF;
          SELECT g.* INTO d FROM platform.activation_challenge_delegations g
            WHERE g.id=ticket AND g.login_name=session_user AND g.verify_response AND g.issued=challenge AND g.peer=cert
              AND g.capability_hash=sha256(capability) AND g.health_target_hash=sha256(convert_to(target,'UTF8'))
              AND g.challenge_egress_permit IS NOT NULL AND g.health_egress_permit IS NULL FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT * INTO p FROM platform.inspect_delegated_challenge_response(ticket,capability,cert,challenge,nonce_digest);
          IF NOT FOUND THEN RETURN; END IF;
          SELECT h.trust_revision,h.approval_revision INTO c FROM platform.installation_challenges h
            JOIN platform.installation_activation_permits e ON (e.tenant_id,e.installation_id,e.work_id,e.claim_token,e.generation_id)=
              (h.tenant_id,h.installation_id,h.work_id,h.claim_token,h.generation)
            WHERE h.tenant_id=d.tenant_id AND h.installation_id=d.installation_id AND h.work_id=d.work_id AND h.claim_token=d.lease
              AND h.generation=d.generation AND h.id=challenge AND e.id=d.challenge_egress_permit AND e.kind='challenge'
              AND e.correlation_id=d.id AND e.consumed_at IS NOT NULL FOR SHARE OF h,e;
          IF NOT FOUND THEN RETURN; END IF;
          permit:=platform.issue_installation_activation_permit(d.tenant_id,d.installation_id,d.work_id,d.lease,d.actor_issuer,d.actor_subject,
            'health',d.health_origin,d.health_target_hash,p.manifest,c.trust_revision,c.approval_revision,d.generation,d.id,sha256(permit_nonce));
          IF permit IS NULL THEN RETURN; END IF;
          SELECT * INTO used FROM platform.consume_installation_activation_permit(d.tenant_id,d.installation_id,permit,d.work_id,d.lease,
            d.actor_issuer,d.actor_subject,'health',d.health_target_hash,d.id,permit_nonce);
          IF NOT FOUND THEN RAISE check_violation USING MESSAGE='INSTALL_HEALTH_DENIED'; END IF;
          UPDATE platform.activation_challenge_delegations SET health_egress_permit=permit WHERE id=d.id;
          RETURN QUERY SELECT p.module,p.installation,p.manifest,p.issued_at,p.expires_at,least(p.remaining_micros,used.remaining_micros),used.private_networks;
        END $f$;
        REVOKE ALL ON FUNCTION platform.claim_delegated_health_egress(uuid,bytea,bytea,uuid,bytea,text,bytea) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.activation_challenge_delegations IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN IF EXISTS(SELECT FROM platform.activation_challenge_delegations WHERE health_origin IS NOT NULL OR health_egress_permit IS NOT NULL)
          THEN RAISE EXCEPTION 'health delegation exists; use forward fix'; END IF; END $b$;
        DROP FUNCTION platform.claim_delegated_health_egress(uuid,bytea,bytea,uuid,bytea,text,bytea);
        DROP TRIGGER guard_delegated_health ON platform.activation_challenge_delegations;
        DROP FUNCTION platform.guard_delegated_health();
        ALTER TABLE platform.activation_challenge_delegations DROP COLUMN health_egress_permit,DROP COLUMN health_target_hash,DROP COLUMN health_origin;
        """);
}
