using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201039000_OperatorProvisionIntent")]
public sealed class OperatorProvisionIntent : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE TABLE integration.operator_provision_scopes(
            login_oid oid PRIMARY KEY, login_name name NOT NULL UNIQUE,
            tenant_id uuid NOT NULL, installation_id uuid NOT NULL, operation_id uuid NOT NULL UNIQUE,
            issuer text NOT NULL, subject text NOT NULL, predecessor uuid,
            reference_id uuid, first_correlation uuid, staged_at timestamptz,
            CHECK ((reference_id IS NULL)=(first_correlation IS NULL) AND (reference_id IS NULL)=(staged_at IS NULL))
        );
        ALTER TABLE integration.operator_provision_scopes ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.operator_provision_scopes FORCE ROW LEVEL SECURITY;
        CREATE POLICY provision_tenant ON integration.operator_provision_scopes USING
            (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.operator_provision_scopes FROM PUBLIC;

        CREATE FUNCTION platform.operator_provision_intent(t uuid,i uuid,op uuid,mac bytea,c uuid)
        RETURNS TABLE(reference_id uuid,status text) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE s integration.operator_provision_scopes; binding record;
        BEGIN
            IF octet_length(mac) IS DISTINCT FROM 32 OR c IS NULL THEN RETURN; END IF;
            PERFORM set_config('crm.tenant_id',t::text,true);
            SELECT * INTO s FROM integration.operator_provision_scopes e WHERE e.tenant_id=t AND e.installation_id=i
                AND e.operation_id=op AND e.login_name=session_user AND e.login_oid=session_user::regrole::oid FOR UPDATE;
            IF NOT FOUND OR platform.lock_active_membership(s.issuer,s.subject,t) IS NOT TRUE THEN RETURN; END IF;
            IF NOT EXISTS(SELECT FROM integration.install_requests WHERE tenant_id=t AND installation_id=i) THEN RETURN; END IF;
            IF s.predecessor IS NULL THEN
                SELECT * INTO binding FROM platform.secret_intent(t,i,'inbound',op,mac,s.issuer,s.subject,c);
            ELSE
                SELECT * INTO binding FROM platform.rotation_intent(t,i,'inbound',op,mac,s.issuer,s.subject,c,s.predecessor);
            END IF;
            IF binding.ref IS NULL OR binding.expected_mac IS DISTINCT FROM mac
                OR (s.reference_id IS NOT NULL AND binding.ref<>s.reference_id) THEN
                RAISE EXCEPTION 'PROVISION_SCOPE_CONFLICT' USING ERRCODE='23514';
            END IF;
            IF binding.state='active' AND s.reference_id=binding.ref AND integration.proved_inbound_binding(t,i,binding.ref) THEN
                RETURN QUERY SELECT binding.ref,'active'::text; RETURN;
            END IF;
            IF platform.proof_key_flow(t,i,binding.ref,s.issuer,s.subject)<>'PROOF_KEY_CONFIRMATION_REQUIRED' THEN
                RAISE EXCEPTION 'CREDENTIAL_INELIGIBLE' USING ERRCODE='23514';
            END IF;
            IF s.reference_id IS NULL THEN
                UPDATE integration.operator_provision_scopes e SET reference_id=binding.ref,first_correlation=c,staged_at=clock_timestamp()
                    WHERE e.login_oid=s.login_oid AND e.tenant_id=t;
            END IF;
            RETURN QUERY SELECT binding.ref,binding.state;
        END $f$;
        REVOKE ALL ON FUNCTION platform.operator_provision_intent(uuid,uuid,uuid,bytea,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.operator_provision_scopes IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.operator_provision_scopes NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.operator_provision_scopes) THEN
            RAISE EXCEPTION 'retain enrolled provisioning scopes; use a forward fix'; END IF; END $f$;
        DROP FUNCTION platform.operator_provision_intent(uuid,uuid,uuid,bytea,uuid);
        DROP TABLE integration.operator_provision_scopes;
        """);
}
