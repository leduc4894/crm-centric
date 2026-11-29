using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128760000_InstallationUninstallRequests")]
public sealed class InstallationUninstallRequests : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.installation_uninstall_requests (
          tenant_id uuid NOT NULL,installation_id uuid NOT NULL,requested_revision bigint NOT NULL,
          operation_id uuid NOT NULL,actor_issuer text NOT NULL,actor_subject text NOT NULL,correlation_id uuid NOT NULL,
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY(tenant_id,installation_id,requested_revision),
          FOREIGN KEY(tenant_id,operation_id) REFERENCES platform.installation_disable_intents(tenant_id,operation_id) ON DELETE RESTRICT
        );
        ALTER TABLE platform.installation_uninstall_requests ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_uninstall_requests FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_uninstall_requests_tenant ON platform.installation_uninstall_requests
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_uninstall_requests FROM PUBLIC;
        CREATE FUNCTION platform.request_installation_uninstall(t uuid,installation uuid,iss text,sub text,expected bigint,correlation uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_phase text; v_revision bigint; v_state text; v_actor_issuer text; v_actor_subject text; v_operation uuid; v_result text;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR t IS DISTINCT FROM NULLIF(current_setting('crm.tenant_id',true),'')::uuid OR expected IS NULL OR expected<1 OR correlation IS NULL
            OR correlation='00000000-0000-0000-0000-000000000000'::uuid THEN RETURN 'unavailable'; END IF;
          IF NOT platform.lock_active_membership(iss,sub,t) OR NOT platform.lock_verified_staff(iss,sub)
            OR NOT EXISTS(SELECT FROM platform.memberships m WHERE m.tenant_id=t AND m.issuer=iss AND m.subject=sub AND m.status='active' AND m.role IN ('owner','admin')) THEN RETURN 'forbidden'; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          SELECT i.phase,i.revision INTO v_phase,v_revision FROM platform.installations i WHERE i.tenant_id=t AND i.id=installation FOR UPDATE;
          IF NOT FOUND THEN RETURN 'not_found'; END IF;
          SELECT d.state,r.actor_issuer,r.actor_subject INTO v_state,v_actor_issuer,v_actor_subject
            FROM platform.installation_uninstall_requests r JOIN platform.installation_disable_intents d ON d.tenant_id=r.tenant_id AND d.operation_id=r.operation_id
            WHERE r.tenant_id=t AND r.installation_id=installation AND r.requested_revision=expected;
          IF FOUND THEN
            IF v_actor_issuer<>iss OR v_actor_subject<>sub THEN RETURN 'stale'; END IF;
            IF v_phase='uninstalled' AND v_revision>2 AND v_revision-2=expected AND v_state='completed' THEN RETURN 'uninstalled'; END IF;
            IF v_phase<>'disabled' OR v_revision<=1 OR v_revision-1<>expected THEN RETURN 'stale'; END IF;
            IF v_state IN ('pending','revoking') THEN RETURN 'pending'; END IF;
            IF v_state='completed' THEN RETURN platform.uninstall_pending_installation(t,installation,iss,sub,v_revision,correlation); END IF;
            RETURN 'unavailable';
          END IF;
          IF v_revision<>expected THEN RETURN 'stale'; END IF;
          IF v_phase NOT IN ('active','degraded') THEN RETURN 'remediation'; END IF;
          v_result:=platform.begin_installation_disable(t,installation,iss,sub,expected,correlation);
          IF v_result<>'pending' THEN RETURN v_result; END IF;
          SELECT d.operation_id INTO v_operation FROM platform.installation_disable_intents d
            WHERE d.tenant_id=t AND d.installation_id=installation AND d.requested_revision=expected;
          IF NOT FOUND THEN RAISE EXCEPTION 'disable request missing'; END IF;
          INSERT INTO platform.installation_uninstall_requests(tenant_id,installation_id,requested_revision,operation_id,actor_issuer,actor_subject,correlation_id)
            VALUES(t,installation,expected,v_operation,iss,sub,correlation);
          RETURN 'pending';
        END $f$;
        REVOKE ALL ON FUNCTION platform.request_installation_uninstall(uuid,uuid,text,text,bigint,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installation_uninstall_requests IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE tenant record; BEGIN
          IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'uninstall request downgrade requires read committed'; END IF;
          FOR tenant IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',tenant.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_uninstall_requests) THEN RAISE EXCEPTION 'uninstall request exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.request_installation_uninstall(uuid,uuid,text,text,bigint,uuid);
        DROP TABLE platform.installation_uninstall_requests;
        """);
}
