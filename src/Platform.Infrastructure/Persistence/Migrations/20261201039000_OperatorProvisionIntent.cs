using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201039000_OperatorProvisionIntent")]
public sealed class OperatorProvisionIntent : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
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

        {{Routine}}
        REVOKE ALL ON FUNCTION platform.operator_provision_intent(uuid,uuid,uuid,bytea,uuid) FROM PUBLIC;
        {{VerifyEnrollmentAcl}}
        """);

    internal const string VerifyEnrollmentAcl = """
        LOCK TABLE integration.operator_provision_scopes IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.operator_provision_scopes NO FORCE ROW LEVEL SECURITY;
        DO $acl$
        DECLARE scope_oid oid := 'integration.operator_provision_scopes'::regclass;
        BEGIN
            IF EXISTS(SELECT FROM pg_catalog.pg_class r,
                    LATERAL pg_catalog.aclexplode(coalesce(r.relacl,pg_catalog.acldefault('r',r.relowner))) a
                    WHERE r.oid=scope_oid AND a.grantee<>r.relowner)
                OR EXISTS(SELECT FROM pg_catalog.pg_attribute col JOIN pg_catalog.pg_class r ON r.oid=col.attrelid,
                    LATERAL pg_catalog.aclexplode(col.attacl) a
                    WHERE r.oid=scope_oid AND a.grantee<>r.relowner)
                OR EXISTS(SELECT FROM pg_catalog.pg_proc p,
                    LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
                    WHERE p.oid='platform.operator_provision_intent(uuid,uuid,uuid,bytea,uuid)'::regprocedure
                    AND a.grantee<>p.proowner AND (a.is_grantable OR NOT EXISTS(
                        SELECT FROM integration.operator_provision_scopes s JOIN pg_catalog.pg_roles r
                            ON (r.oid,r.rolname)=(s.login_oid,s.login_name)
                        WHERE s.login_oid=a.grantee))) THEN
                RAISE EXCEPTION 'PROVISION_SCOPE_ACL_INVALID' USING ERRCODE='42501';
            END IF;
        END $acl$;
        ALTER TABLE integration.operator_provision_scopes FORCE ROW LEVEL SECURITY;
        """;

    internal const string Routine = """
        CREATE OR REPLACE FUNCTION platform.operator_provision_intent(t uuid,i uuid,op uuid,mac bytea,c uuid)
        RETURNS TABLE(reference_id uuid,status text) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE s integration.operator_provision_scopes; binding record; authenticated_oid oid;
        BEGIN
            IF octet_length(mac) IS DISTINCT FROM 32 OR c IS NULL THEN RETURN; END IF;
            -- Recheck the enrolled login's effective privileges, including grants added after enrollment.
            SELECT r.oid INTO authenticated_oid FROM pg_catalog.pg_roles r WHERE r.rolname=session_user AND r.rolcanlogin
                AND NOT (r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolbypassrls)
                AND NOT EXISTS(SELECT FROM pg_catalog.pg_auth_members m WHERE m.member=r.oid OR m.roleid=r.oid)
                AND NOT has_database_privilege(r.oid,current_database(),'CREATE,TEMPORARY,CONNECT WITH GRANT OPTION')
                AND NOT has_schema_privilege(r.oid,'platform','CREATE,USAGE WITH GRANT OPTION')
                AND NOT EXISTS(SELECT FROM pg_catalog.pg_namespace n WHERE n.nspname !~ '^pg_' AND n.nspname NOT IN ('platform','information_schema')
                    AND has_schema_privilege(r.oid,n.oid,'USAGE,CREATE'))
                AND NOT EXISTS(SELECT FROM pg_catalog.pg_proc p WHERE p.pronamespace='platform'::regnamespace
                    AND (has_function_privilege(r.oid,p.oid,'EXECUTE WITH GRANT OPTION')
                      OR (p.oid<>'platform.operator_provision_intent(uuid,uuid,uuid,bytea,uuid)'::regprocedure
                        AND has_function_privilege(r.oid,p.oid,'EXECUTE'))))
                AND NOT EXISTS(SELECT FROM pg_catalog.pg_class p WHERE p.relnamespace='platform'::regnamespace
                    AND (has_table_privilege(r.oid,p.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER,MAINTAIN')
                        OR has_any_column_privilege(r.oid,p.oid,'SELECT,INSERT,UPDATE,REFERENCES')));
            IF NOT FOUND THEN RETURN; END IF;
            PERFORM set_config('crm.tenant_id',t::text,true);
            SELECT * INTO s FROM integration.operator_provision_scopes e WHERE e.tenant_id=t AND e.installation_id=i
                AND e.operation_id=op AND e.login_name=session_user AND e.login_oid=authenticated_oid FOR UPDATE;
            IF NOT FOUND OR platform.lock_active_membership(s.issuer,s.subject,t) IS NOT TRUE THEN RETURN; END IF;
            IF NOT EXISTS(SELECT FROM integration.install_requests WHERE tenant_id=t AND installation_id=i) THEN RETURN; END IF;
            PERFORM integration.lock_provisioning_installation(t,i);
            PERFORM pg_advisory_xact_lock(hashtextextended(t::text || op::text,0));
            IF s.reference_id IS NULL AND EXISTS(SELECT FROM integration.credential_bindings b
                WHERE b.tenant_id=t AND b.operation_id=op) THEN
                RAISE EXCEPTION 'PROVISION_SCOPE_CONFLICT' USING ERRCODE='23514';
            END IF;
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
        """;

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.operator_provision_scopes IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.operator_provision_scopes NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.operator_provision_scopes) THEN
            RAISE EXCEPTION 'retain enrolled provisioning scopes; use a forward fix'; END IF; END $f$;
        DROP FUNCTION platform.operator_provision_intent(uuid,uuid,uuid,bytea,uuid);
        DROP TABLE integration.operator_provision_scopes;
        """);
}
