using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Reservation only, never an allow. The trusted caller must authenticate the
// receiver, independently validate token/introspection and mapping, and commit
// authorization checks and any allow in this same transaction. Ungranted.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128580000_IntegrationAuthorizationReplay")]
public sealed class IntegrationAuthorizationReplay : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.integration_authorization_clock (
          singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),last_seen timestamptz NOT NULL
        );
        INSERT INTO platform.integration_authorization_clock(singleton,last_seen) VALUES(true,clock_timestamp());
        REVOKE ALL ON platform.integration_authorization_clock FROM PUBLIC;
        CREATE TABLE platform.integration_authorization_checks (
          tenant_id uuid NOT NULL,installation_id uuid NOT NULL,generation_id uuid NOT NULL,receiver_id uuid NOT NULL,check_id uuid NOT NULL,action_run_id uuid NOT NULL,
          action_id text NOT NULL,endpoint_hash bytea NOT NULL CHECK(octet_length(endpoint_hash)=32),request_hash bytea NOT NULL CHECK(octet_length(request_hash)=32),token_expires_at timestamptz NOT NULL,
          reserved_at timestamptz NOT NULL,decision_expires_at timestamptz NOT NULL,retain_until timestamptz NOT NULL,correlation_id uuid NOT NULL,
          PRIMARY KEY(tenant_id,receiver_id,check_id),UNIQUE(receiver_id,check_id),
          FOREIGN KEY(tenant_id) REFERENCES platform.tenants(id) ON DELETE RESTRICT,
          FOREIGN KEY(tenant_id,installation_id) REFERENCES platform.installations(tenant_id,id) ON DELETE RESTRICT,
          CHECK(decision_expires_at>reserved_at AND decision_expires_at<=reserved_at+interval '5 seconds'),
          CHECK(retain_until>=reserved_at+interval '24 hours' AND retain_until>=token_expires_at+interval '24 hours' AND retain_until>=decision_expires_at+interval '24 hours')
        );
        ALTER TABLE platform.integration_authorization_checks ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.integration_authorization_checks FORCE ROW LEVEL SECURITY;
        CREATE POLICY integration_authorization_checks_tenant ON platform.integration_authorization_checks
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.integration_authorization_checks FROM PUBLIC;
        CREATE FUNCTION platform.reserve_integration_authorization_check(p_tenant uuid,p_installation uuid,p_generation uuid,p_receiver uuid,p_check uuid,p_action_run uuid,p_action_id text,p_endpoint_hash bytea,p_hash bytea,p_expiry timestamptz,p_correlation uuid)
        RETURNS TABLE(reserved_at timestamptz,decision_expires_at timestamptz,retain_until timestamptz)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_last timestamptz; v_now timestamptz; v_decision timestamptz; v_retain timestamptz;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR p_tenant IS NULL OR p_installation IS NULL OR p_installation='00000000-0000-0000-0000-000000000000'::uuid
            OR p_generation IS NULL OR p_generation='00000000-0000-0000-0000-000000000000'::uuid OR p_receiver IS NULL OR p_receiver='00000000-0000-0000-0000-000000000000'::uuid
            OR p_check IS NULL OR p_check='00000000-0000-0000-0000-000000000000'::uuid OR p_action_run IS NULL OR p_action_run='00000000-0000-0000-0000-000000000000'::uuid
            OR p_action_id IS NULL OR length(p_action_id)>128 OR p_action_id !~ '^[a-z][a-zA-Z0-9.-]*[.]v[1-9][0-9]*$'
            OR p_endpoint_hash IS NULL OR octet_length(p_endpoint_hash)<>32 OR p_hash IS NULL OR octet_length(p_hash)<>32 OR p_expiry IS NULL OR NOT isfinite(p_expiry)
            OR p_expiry>=TIMESTAMPTZ '9999-12-30 23:59:59.999999+00' OR p_correlation IS NULL OR p_correlation='00000000-0000-0000-0000-000000000000'::uuid THEN RETURN; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          SELECT c.last_seen INTO v_last FROM platform.integration_authorization_clock c WHERE c.singleton FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          v_now:=clock_timestamp();
          IF NOT isfinite(v_now) OR v_now<v_last OR p_expiry<=v_now THEN RETURN; END IF;
          v_decision:=least(v_now+interval '5 seconds',p_expiry);
          v_retain:=greatest(v_now+interval '24 hours',p_expiry+interval '24 hours',v_decision+interval '24 hours');
          UPDATE platform.integration_authorization_clock SET last_seen=v_now WHERE singleton;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          RETURN QUERY INSERT INTO platform.integration_authorization_checks(tenant_id,installation_id,generation_id,receiver_id,check_id,action_run_id,action_id,endpoint_hash,request_hash,token_expires_at,reserved_at,decision_expires_at,retain_until,correlation_id)
            VALUES(p_tenant,p_installation,p_generation,p_receiver,p_check,p_action_run,p_action_id,p_endpoint_hash,p_hash,p_expiry,v_now,v_decision,v_retain,p_correlation)
            ON CONFLICT(receiver_id,check_id) DO NOTHING
            RETURNING integration_authorization_checks.reserved_at,integration_authorization_checks.decision_expires_at,integration_authorization_checks.retain_until;
        END $f$;
        REVOKE ALL ON FUNCTION platform.reserve_integration_authorization_check(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'authorization replay downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.integration_authorization_checks,platform.integration_authorization_clock IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.integration_authorization_checks) THEN RAISE EXCEPTION 'authorization reservations exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.reserve_integration_authorization_check(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,uuid);
        DROP TABLE platform.integration_authorization_checks;
        DROP TABLE platform.integration_authorization_clock;
        """);
}
