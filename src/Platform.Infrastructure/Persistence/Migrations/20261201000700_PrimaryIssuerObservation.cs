using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201000700_PrimaryIssuerObservation")]
public sealed class PrimaryIssuerObservation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql("""
        CREATE TABLE platform.primary_issuer_observation_grants(
          id uuid PRIMARY KEY,tenant uuid NOT NULL,installation uuid NOT NULL,work uuid NOT NULL,lease bigint NOT NULL,
          generation uuid NOT NULL,login_oid oid NOT NULL,login_name name NOT NULL,peer bytea NOT NULL,cap_hash bytea NOT NULL,
          evidence bytea NOT NULL,expires_at timestamptz NOT NULL,
          CHECK (octet_length(peer)=32 AND octet_length(cap_hash)=32 AND octet_length(evidence)=32));
        REVOKE ALL ON platform.primary_issuer_observation_grants FROM PUBLIC;
        CREATE FUNCTION platform.primary_issuer_observation_snapshot(t uuid,i uuid,w uuid,lease bigint,g uuid,cert bytea)
        RETURNS TABLE(issuer text,audience text,gate text,scopes text[],digest bytea,deadline timestamptz)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE auth record; proof record; approval record;
        BEGIN
          IF current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' THEN RETURN; END IF;
          SELECT * INTO auth FROM platform.resolve_issuer_authority_lease(t,i,w,lease,cert);
          IF NOT FOUND THEN RETURN; END IF;
          SELECT * INTO proof FROM platform.lock_installation_activation_proof(t,i,auth.actor_issuer,auth.actor_subject);
          IF NOT FOUND THEN RETURN; END IF;
          SELECT * INTO approval FROM platform.get_installation_activation_approval(t,i,auth.actor_issuer,auth.actor_subject);
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY SELECT b.issuer,b.audience,x.gate_audience,x.scopes,
            sha256(convert_to(jsonb_build_array(to_jsonb(auth),to_jsonb(proof),to_jsonb(approval),to_jsonb(b),to_jsonb(x),
            to_jsonb(r),to_jsonb(c),m.id,m.version,m.role,h.revision,encode(h.content_hash,'hex'),eh.revision,eh.allowed_origins,
            encode(sha256(ph.snapshot),'hex'),a.approved_at)::text,'UTF8')),least(a.approved_at+interval '24 hours',wk.lease_until)
            FROM platform.installation_issuer_bindings b JOIN platform.installation_issuer_provision_intents x
              ON (x.tenant_id,x.installation_id,x.generation_id,x.operation_id,x.approval_revision,x.audience,x.admin_origin,x.realm)=
                 (b.tenant_id,b.installation_id,b.generation_id,b.client_uuid,b.approval_revision,b.audience,b.admin_origin,b.realm)
            JOIN platform.issuer_authority_prepared_receipts r ON (r.tenant_id,r.installation_id,r.work_id,r.claim_token,r.approval_revision)=
              (t,i,w,lease,b.approval_revision) AND x.operation_id=ANY(r.operation_ids) AND r.trust_revision=auth.trust_revision
            JOIN platform.installation_credential_intents c ON (c.tenant_id,c.installation_id,c.work_id,c.generation_id,c.operation_id)=(t,i,w,g,x.challenge_operation_id)
            JOIN platform.integration_receiver_trust_head h ON h.singleton AND h.revision=b.receiver_revision AND h.content_hash=sha256(h.snapshot)
            JOIN platform.installation_trust_head ph ON ph.singleton AND ph.revision=r.trust_revision
            JOIN platform.installation_egress_policy_head eh ON eh.singleton AND b.audience=ANY(eh.allowed_origins)
            JOIN platform.installation_work wk ON wk.tenant_id=t AND wk.id=w AND wk.claim_token=lease
            JOIN platform.installation_approvals a ON (a.tenant_id,a.installation_id,a.approval_revision)=(t,i,b.approval_revision)
            JOIN platform.memberships m ON m.tenant_id=t AND m.issuer=auth.actor_issuer AND m.subject=auth.actor_subject AND m.status='active'
            WHERE (b.tenant_id,b.installation_id,b.generation_id)=(t,i,g) AND b.primary_binding AND b.approval_revision=auth.approval_revision
              AND x.work_id=w AND x.actor_issuer=auth.actor_issuer AND x.actor_subject=auth.actor_subject
              AND x.state='client_disabled' AND x.retirement_state='pending' AND c.state='stored' AND c.vault_version=1
              AND b.issuer=x.admin_origin||'/realms/'||x.realm AND a.approved_at<=clock_timestamp()
            FOR SHARE OF b,x,r,c,h,ph,eh,wk,a,m;
        END $f$;
        REVOKE ALL ON FUNCTION platform.primary_issuer_observation_snapshot(uuid,uuid,uuid,bigint,uuid,bytea) FROM PUBLIC;
        CREATE FUNCTION platform.read_primary_issuer_observation(ticket uuid,capability bytea,cert bytea)
        RETURNS TABLE(installation uuid,generation uuid,issuer text,audience text,gate text,scopes text[],digest bytea,remaining_micros bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE d platform.primary_issuer_observation_grants; p record; remaining bigint;
        BEGIN
          IF NOT platform.bootstrap_sensitive_logging_safe() THEN RETURN; END IF;
          SELECT g.* INTO d FROM platform.primary_issuer_observation_grants g JOIN pg_roles r ON (r.oid,r.rolname)=(g.login_oid,g.login_name)
            WHERE g.id=ticket AND g.peer=cert AND g.cap_hash=sha256(capability) AND r.rolname=session_user AND r.rolcanlogin
              AND NOT r.rolsuper AND NOT r.rolbypassrls AND g.expires_at>clock_timestamp() FOR SHARE OF g;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT * INTO p FROM platform.primary_issuer_observation_snapshot(d.tenant,d.installation,d.work,d.lease,d.generation,cert);
          IF NOT FOUND OR p.digest<>d.evidence THEN RETURN; END IF;
          remaining:=floor(extract(epoch FROM (least(p.deadline,d.expires_at)-clock_timestamp()))*1000000)::bigint;
          IF remaining<=0 THEN RETURN; END IF;
          RETURN QUERY SELECT d.installation,d.generation,p.issuer,p.audience,p.gate,p.scopes,p.digest,remaining;
        END $f$;
        REVOKE ALL ON FUNCTION platform.read_primary_issuer_observation(uuid,bytea,bytea) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql("""
        LOCK TABLE platform.primary_issuer_observation_grants IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN IF EXISTS(SELECT FROM platform.primary_issuer_observation_grants) THEN RAISE EXCEPTION 'issuer observations exist; use forward fix'; END IF; END $b$;
        DROP FUNCTION platform.read_primary_issuer_observation(uuid,bytea,bytea);
        DROP FUNCTION platform.primary_issuer_observation_snapshot(uuid,uuid,uuid,bigint,uuid,bytea);
        DROP TABLE platform.primary_issuer_observation_grants;
        """);
}
