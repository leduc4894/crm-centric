using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261130840000_IssuerAuthorityLeaseOwnership")]
public sealed class IssuerAuthorityLeaseOwnership : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.issuer_authority_enrollments (
          tenant_id uuid NOT NULL REFERENCES platform.tenants(id), enrollment_id uuid NOT NULL DEFAULT gen_random_uuid(),
          login_oid oid NOT NULL, login_name name NOT NULL, cert_sha256 bytea NOT NULL CHECK(octet_length(cert_sha256)=32),
          revoked_at timestamptz, PRIMARY KEY(tenant_id,enrollment_id)
        );
        CREATE UNIQUE INDEX issuer_authority_active_login ON platform.issuer_authority_enrollments(tenant_id,login_oid) WHERE revoked_at IS NULL;
        CREATE UNIQUE INDEX issuer_authority_active_cert ON platform.issuer_authority_enrollments(tenant_id,cert_sha256) WHERE revoked_at IS NULL;
        CREATE TABLE platform.issuer_authority_lease_bindings (
          tenant_id uuid NOT NULL, work_id uuid NOT NULL, claim_token bigint NOT NULL CHECK(claim_token>0),
          installation_id uuid NOT NULL, enrollment_id uuid NOT NULL, approval_revision bigint NOT NULL, trust_revision bigint NOT NULL,
          correlation_id uuid NOT NULL, PRIMARY KEY(tenant_id,work_id,claim_token),
          FOREIGN KEY(tenant_id,work_id) REFERENCES platform.installation_work(tenant_id,id),
          FOREIGN KEY(tenant_id,installation_id,approval_revision) REFERENCES platform.installation_approvals(tenant_id,installation_id,approval_revision),
          FOREIGN KEY(tenant_id,enrollment_id) REFERENCES platform.issuer_authority_enrollments(tenant_id,enrollment_id)
        );
        ALTER TABLE platform.issuer_authority_enrollments ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.issuer_authority_enrollments FORCE ROW LEVEL SECURITY;
        ALTER TABLE platform.issuer_authority_lease_bindings ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.issuer_authority_lease_bindings FORCE ROW LEVEL SECURITY;
        CREATE POLICY issuer_enrollment_tenant ON platform.issuer_authority_enrollments
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        CREATE POLICY issuer_lease_binding_tenant ON platform.issuer_authority_lease_bindings
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);

        CREATE FUNCTION platform.restrict_issuer_enrollment_update() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          IF OLD.revoked_at IS NOT NULL OR NEW.revoked_at IS NULL OR
             (NEW.tenant_id,NEW.enrollment_id,NEW.login_oid,NEW.login_name,NEW.cert_sha256) IS DISTINCT FROM
             (OLD.tenant_id,OLD.enrollment_id,OLD.login_oid,OLD.login_name,OLD.cert_sha256)
          THEN RAISE EXCEPTION 'INSTALL_ISSUER_ENROLLMENT_IMMUTABLE'; END IF;
          RETURN NEW;
        END $f$;
        CREATE TRIGGER issuer_enrollment_update BEFORE UPDATE ON platform.issuer_authority_enrollments
          FOR EACH ROW EXECUTE FUNCTION platform.restrict_issuer_enrollment_update();

        CREATE FUNCTION platform.claim_bound_issuer_preparation(t uuid)
        RETURNS TABLE(work_id uuid,claim_token bigint,installation_id uuid,correlation_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE enrollment uuid; claimed record; v_trust_revision bigint;
        BEGIN
          IF t IS NULL OR current_setting('transaction_isolation')<>'read committed' THEN RETURN; END IF;
          PERFORM set_config('crm.tenant_id',t::text,true);
          SELECT e.enrollment_id INTO enrollment FROM platform.issuer_authority_enrollments e
            JOIN pg_roles r ON r.oid=e.login_oid AND r.rolname=e.login_name
            WHERE e.tenant_id=t AND r.rolname=session_user AND r.rolcanlogin AND e.revoked_at IS NULL FOR SHARE OF e;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT h.revision INTO v_trust_revision FROM platform.installation_trust_head h
            WHERE h.singleton AND h.revision>0 AND h.snapshot IS NOT NULL FOR SHARE;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT * INTO claimed FROM platform.claim_issuer_preparation(t);
          IF NOT FOUND THEN RETURN; END IF;
          INSERT INTO platform.issuer_authority_lease_bindings
            (tenant_id,work_id,claim_token,installation_id,enrollment_id,approval_revision,trust_revision,correlation_id)
            SELECT t,claimed.work_id,claimed.claim_token,i.id,enrollment,i.active_approval_revision,v_trust_revision,claimed.correlation_id
            FROM platform.installations i WHERE i.tenant_id=t AND i.id=claimed.installation_id;
          IF NOT FOUND THEN RAISE EXCEPTION 'INSTALL_ISSUER_LEASE_BINDING_FAILED'; END IF;
          RETURN QUERY SELECT claimed.work_id,claimed.claim_token,claimed.installation_id,claimed.correlation_id;
        END $f$;

        CREATE FUNCTION platform.resolve_issuer_authority_lease(t uuid,installation uuid,work uuid,token bigint,peer bytea)
        RETURNS TABLE(actor_issuer text,actor_subject text,approval_revision bigint,trust_revision bigint,correlation_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE candidate record;
        BEGIN
          IF t IS NULL OR installation IS NULL OR work IS NULL OR token IS NULL OR token<1 OR peer IS NULL OR octet_length(peer)<>32
             OR current_setting('transaction_isolation')<>'read committed' THEN RETURN; END IF;
          PERFORM set_config('crm.tenant_id',t::text,true);
          SELECT a.actor_issuer,a.actor_subject,b.approval_revision,b.trust_revision,b.correlation_id INTO candidate
            FROM platform.issuer_authority_lease_bindings b
            JOIN platform.issuer_authority_enrollments e ON e.tenant_id=b.tenant_id AND e.enrollment_id=b.enrollment_id
            JOIN pg_roles r ON r.oid=e.login_oid AND r.rolname=e.login_name AND r.rolcanlogin
            JOIN platform.installation_work w ON w.tenant_id=b.tenant_id AND w.id=b.work_id AND w.installation_id=b.installation_id
            JOIN platform.installations i ON i.tenant_id=b.tenant_id AND i.id=b.installation_id AND i.active_approval_revision=b.approval_revision
            JOIN platform.installation_approvals a ON a.tenant_id=i.tenant_id AND a.installation_id=i.id AND a.approval_revision=b.approval_revision
            JOIN platform.installation_trust_head h ON h.singleton AND h.revision=b.trust_revision AND h.snapshot IS NOT NULL
            WHERE b.tenant_id=t AND b.installation_id=installation AND b.work_id=work AND b.claim_token=token
              AND e.cert_sha256=peer AND e.revoked_at IS NULL AND w.state='leased' AND w.claim_token=token
              AND w.lease_until>clock_timestamp() AND i.phase='activating' AND a.approved_at>clock_timestamp()-interval '24 hours'
            FOR SHARE OF e,h,i,w,a;
          IF NOT FOUND THEN RETURN; END IF;
          PERFORM FROM platform.get_installation_activation_approval(t,installation,candidate.actor_issuer,candidate.actor_subject) approval
            WHERE approval.approval_revision=candidate.approval_revision;
          IF NOT FOUND THEN RETURN; END IF;
          IF NOT EXISTS (SELECT FROM platform.installation_work w WHERE w.tenant_id=t AND w.id=work AND w.claim_token=token
                           AND w.lease_until>clock_timestamp()) THEN RETURN; END IF;
          RETURN QUERY SELECT candidate.actor_issuer,candidate.actor_subject,candidate.approval_revision,candidate.trust_revision,candidate.correlation_id;
        END $f$;
        REVOKE ALL ON platform.issuer_authority_enrollments, platform.issuer_authority_lease_bindings FROM PUBLIC;
        REVOKE ALL ON FUNCTION platform.restrict_issuer_enrollment_update(),platform.claim_bound_issuer_preparation(uuid),
          platform.resolve_issuer_authority_lease(uuid,uuid,uuid,bigint,bytea) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $guard$ BEGIN
          IF current_setting('transaction_isolation')<>'read committed' THEN
            RAISE EXCEPTION 'issuer authority downgrade requires read committed' USING ERRCODE='25001';
          END IF;
        END $guard$;
        LOCK TABLE platform.issuer_authority_enrollments,platform.issuer_authority_lease_bindings IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.issuer_authority_enrollments) THEN RAISE EXCEPTION 'issuer enrollments exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.resolve_issuer_authority_lease(uuid,uuid,uuid,bigint,bytea),platform.claim_bound_issuer_preparation(uuid);
        DROP TABLE platform.issuer_authority_lease_bindings,platform.issuer_authority_enrollments;
        DROP FUNCTION platform.restrict_issuer_enrollment_update();
        """);
}
