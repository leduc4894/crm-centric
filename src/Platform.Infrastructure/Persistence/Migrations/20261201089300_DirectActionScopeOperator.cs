using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201089300_DirectActionScopeOperator")]
public sealed class DirectActionScopeOperator : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE TABLE integration.direct_action_scope_operator (
          tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
          login_oid oid NOT NULL, login_name name NOT NULL,
          active boolean NOT NULL DEFAULT true,
          PRIMARY KEY(tenant_id,login_oid,login_name)
        );
        CREATE TABLE integration.direct_action_scope_audit (
          id uuid PRIMARY KEY, tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
          actor_oid oid NOT NULL, actor_name name NOT NULL,
          worker_oid oid NOT NULL, worker_name name NOT NULL,
          active boolean NOT NULL, correlation_id uuid NOT NULL,
          created_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        ALTER TABLE integration.direct_action_scope_operator ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_scope_operator FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_scope_audit ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_scope_audit FORCE ROW LEVEL SECURITY;
        CREATE POLICY scope_operator_tenant ON integration.direct_action_scope_operator
          USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        CREATE POLICY scope_audit_tenant ON integration.direct_action_scope_audit
          USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.direct_action_scope_operator,integration.direct_action_scope_audit FROM PUBLIC;
        DO $acl$
        BEGIN
          IF EXISTS (SELECT FROM pg_catalog.pg_class c
            CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(c.relacl,pg_catalog.acldefault('r',c.relowner))) a
            WHERE c.oid IN ('integration.direct_action_scope_operator'::regclass,'integration.direct_action_scope_audit'::regclass)
              AND a.grantee<>c.relowner) THEN
            RAISE EXCEPTION 'DIRECT_ACTION_SCOPE_ACL_INVALID' USING ERRCODE='42501';
          END IF;
        END $acl$;
        ALTER TABLE integration.direct_action_worker_authority ADD COLUMN require_privilege_validation boolean NOT NULL DEFAULT false;
        CREATE FUNCTION integration.direct_action_worker_role_valid(worker_role name) RETURNS boolean
        LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog AS $valid$

          WITH required(signature) AS (SELECT unnest(ARRAY[
            'platform.list_direct_action_worker_tenants(uuid,integer)',
            'platform.claim_direct_action(uuid,text,integer)',
            'platform.read_direct_action_lease(uuid,uuid,uuid)',
            'platform.read_direct_action_contract(uuid,uuid,uuid)',
            'platform.read_direct_action_attempt_context(uuid,uuid,uuid)',
            'platform.permit_direct_action_permanent_v1(uuid,uuid,uuid)',
            'platform.permit_direct_action(uuid,uuid,uuid)',
            'platform.complete_direct_action(uuid,uuid,uuid,uuid,text,uuid)',
            'platform.finish_direct_action_before_permit(uuid,uuid,uuid,text,uuid)',
            'platform.read_direct_action_retry_context(uuid,uuid,uuid,uuid)',
            'platform.retry_direct_action(uuid,uuid,uuid,uuid,integer,uuid)',
            'platform.recover_direct_action(uuid,uuid)',
            'platform.recover_direct_action_batch(uuid,integer)']::text[])),
          allowed AS (SELECT pg_catalog.to_regprocedure(signature)::oid AS oid FROM required)
          SELECT EXISTS(SELECT FROM pg_catalog.pg_roles r WHERE r.rolname=session_user AND r.rolcanlogin
              AND NOT(r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication)
              AND NOT EXISTS(SELECT FROM pg_catalog.pg_auth_members m WHERE m.member=r.oid OR m.roleid=r.oid))
            AND has_schema_privilege(worker_role,'platform','USAGE')
            AND NOT has_database_privilege(worker_role,current_database(),'CREATE')
            AND NOT has_schema_privilege(worker_role,'public','CREATE')
            AND (SELECT count(*) FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname='integration' AND c.relname IN ('direct_action_outbox','direct_action_attempt','direct_action_worker_authority','direct_action_grants','direct_action_grant_audit','direct_action_reconciliation') AND c.relrowsecurity AND c.relforcerowsecurity)=6
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_namespace n WHERE n.nspname IN ('platform','integration','audit','crm','outbox')
              AND (has_schema_privilege(worker_role,n.oid,'CREATE') OR pg_has_role(worker_role,n.nspowner,'MEMBER')))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname IN ('platform','integration','audit','crm','outbox') AND c.relkind IN ('r','p','v','m','f')
              AND (pg_has_role(worker_role,c.relowner,'MEMBER') OR has_table_privilege(worker_role,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER') OR has_any_column_privilege(worker_role,c.oid,'SELECT,INSERT,UPDATE,REFERENCES')))
            AND NOT EXISTS(SELECT FROM allowed a LEFT JOIN pg_catalog.pg_proc p ON p.oid=a.oid
              WHERE p.oid IS NULL OR NOT p.prosecdef OR NOT coalesce('search_path=pg_catalog'=ANY(p.proconfig),false)
                OR has_function_privilege('public',p.oid,'EXECUTE') OR NOT has_function_privilege(worker_role,p.oid,'EXECUTE'))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
              WHERE n.nspname IN ('platform','integration','audit','crm','outbox') AND
              (pg_has_role(worker_role,p.proowner,'MEMBER') OR (has_function_privilege(worker_role,p.oid,'EXECUTE') AND p.oid NOT IN (SELECT oid FROM allowed WHERE oid IS NOT NULL))))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_proc p
              CROSS JOIN LATERAL pg_catalog.aclexplode(p.proacl) acl
              JOIN pg_catalog.pg_roles r ON r.oid=acl.grantee
              WHERE r.rolname=worker_role AND acl.privilege_type='EXECUTE'
                AND p.oid NOT IN (SELECT oid FROM allowed WHERE oid IS NOT NULL))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
              WHERE n.nspname='pg_catalog' AND p.proname IN ('pg_read_file','pg_read_binary_file','pg_ls_dir','pg_stat_file',
                'lo_import','lo_export','pg_ls_logdir','pg_ls_waldir','pg_ls_archive_statusdir','pg_ls_tmpdir',
                'pg_ls_replslotdir','pg_ls_logicalmapdir','pg_ls_logicalsnapdir') AND has_function_privilege(worker_role,p.oid,'EXECUTE'))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
              WHERE n.nspname NOT IN ('pg_catalog','information_schema') AND p.prosecdef
                AND has_schema_privilege(worker_role,n.oid,'USAGE') AND has_function_privilege(worker_role,p.oid,'EXECUTE')
                AND p.oid NOT IN (SELECT oid FROM allowed WHERE oid IS NOT NULL))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname NOT IN ('pg_catalog','information_schema') AND n.nspname NOT LIKE 'pg_toast%'
                AND n.nspname NOT LIKE 'pg_temp_%' AND c.relkind IN ('r','p','v','m','f')
                AND (pg_has_role(worker_role,c.relowner,'MEMBER') OR has_table_privilege(worker_role,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER') OR has_any_column_privilege(worker_role,c.oid,'SELECT,INSERT,UPDATE,REFERENCES')))

        $valid$;
        REVOKE ALL ON FUNCTION integration.direct_action_worker_role_valid(name) FROM PUBLIC;
        CREATE OR REPLACE FUNCTION integration.require_direct_action_worker(t uuid) RETURNS void
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $worker$
        DECLARE attest boolean;
        BEGIN
          IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          SELECT s.require_privilege_validation INTO attest FROM integration.direct_action_worker_authority s
            JOIN pg_catalog.pg_roles r ON (r.oid,r.rolname)=(s.login_oid,s.login_name)
            WHERE s.tenant_id=t AND s.active AND r.rolname=session_user AND r.rolcanlogin
              AND NOT(r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication) FOR SHARE OF s;
          IF NOT FOUND OR (attest AND NOT integration.direct_action_worker_role_valid(session_user::name)) THEN RAISE insufficient_privilege; END IF;
        END $worker$;
        REVOKE ALL ON FUNCTION integration.require_direct_action_worker(uuid) FROM PUBLIC;
        CREATE OR REPLACE FUNCTION platform.list_direct_action_worker_tenants(after_id uuid,page_size integer)
        RETURNS TABLE(id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $list$
        BEGIN
          IF page_size IS NULL OR page_size<1 OR page_size>100 THEN RAISE invalid_parameter_value; END IF;
          RETURN QUERY SELECT a.tenant_id FROM integration.direct_action_worker_authority a
            JOIN pg_catalog.pg_roles r ON (r.oid,r.rolname)=(a.login_oid,a.login_name)
            WHERE r.rolname=session_user AND r.rolcanlogin AND NOT(r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication)
              AND a.active AND (NOT a.require_privilege_validation OR integration.direct_action_worker_role_valid(session_user::name))
              AND (after_id IS NULL OR a.tenant_id>after_id)
            ORDER BY a.tenant_id LIMIT page_size;
        END $list$;
        CREATE FUNCTION platform.set_direct_action_worker_scope(t uuid, worker text, enabled boolean, correlation uuid)
        RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE actor_oid oid; worker_oid oid; worker_name name;
        BEGIN
          IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid
              OR worker IS NULL OR length(worker) NOT BETWEEN 1 AND 63 OR enabled IS NULL
              OR correlation IS NULL OR correlation='00000000-0000-0000-0000-000000000000'::uuid THEN
            RAISE EXCEPTION 'DIRECT_ACTION_SCOPE_ARGUMENT_INVALID' USING ERRCODE='22023';
          END IF;
          SELECT r.oid INTO actor_oid FROM pg_catalog.pg_roles r
            JOIN integration.direct_action_scope_operator o ON (o.login_oid,o.login_name)=(r.oid,r.rolname)
            WHERE o.tenant_id=t AND o.active AND r.rolname=session_user AND r.rolcanlogin
              AND NOT(r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication)
              AND NOT EXISTS(SELECT FROM pg_catalog.pg_auth_members m WHERE m.member=r.oid OR m.roleid=r.oid)
            FOR SHARE OF o;
          IF NOT FOUND THEN RAISE insufficient_privilege; END IF;
          SELECT r.oid,r.rolname INTO worker_oid,worker_name FROM pg_catalog.pg_roles r
            WHERE r.rolname=worker AND (NOT enabled OR (r.rolcanlogin
              AND NOT(r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication)
              AND NOT EXISTS(SELECT FROM pg_catalog.pg_auth_members m WHERE m.member=r.oid OR m.roleid=r.oid)));
          IF NOT FOUND OR (enabled AND (worker_oid=actor_oid OR NOT integration.direct_action_worker_role_valid(worker_name))) THEN
            RAISE EXCEPTION 'DIRECT_ACTION_SCOPE_WORKER_INVALID' USING ERRCODE='22023';
          END IF;
          INSERT INTO integration.direct_action_worker_authority(tenant_id,login_oid,login_name,active,require_privilege_validation)
            VALUES(t,worker_oid,worker_name,enabled,true)
            ON CONFLICT (tenant_id,login_oid,login_name) DO UPDATE SET active=excluded.active,require_privilege_validation=true;
          IF NOT enabled THEN
            UPDATE integration.direct_action_outbox SET lease_until='-infinity'::timestamptz
              WHERE tenant_id=t AND state='leased';
          END IF;
          INSERT INTO integration.direct_action_scope_audit(id,tenant_id,actor_oid,actor_name,worker_oid,worker_name,active,correlation_id)
            VALUES(gen_random_uuid(),t,actor_oid,session_user,worker_oid,worker_name,enabled,correlation);
        END $f$;
        REVOKE ALL ON FUNCTION platform.set_direct_action_worker_scope(uuid,text,boolean,uuid) FROM PUBLIC;
        DO $acl$
        BEGIN
          IF EXISTS (SELECT FROM pg_catalog.pg_proc p
            CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
            WHERE p.oid='platform.set_direct_action_worker_scope(uuid,text,boolean,uuid)'::regprocedure AND a.grantee<>p.proowner) THEN
            RAISE EXCEPTION 'DIRECT_ACTION_SCOPE_ACL_INVALID' USING ERRCODE='42501';
          END IF;
        END $acl$;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("DO $f$ BEGIN RAISE EXCEPTION 'DIRECT_ACTION_SCOPE_ROLLBACK_UNSAFE'; END $f$;");
}
