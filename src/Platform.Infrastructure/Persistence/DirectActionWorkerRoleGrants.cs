using Npgsql;

namespace Platform.Infrastructure.Persistence;

// Validation is performed as the worker's authenticated login before any claim.
internal static class DirectActionWorkerRoleGrants
{
    internal static async Task ValidateSelfAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("""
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
          SELECT current_user=session_user
            AND EXISTS(SELECT FROM pg_catalog.pg_roles r WHERE r.rolname=session_user AND r.rolcanlogin
              AND NOT(r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication)
              AND NOT EXISTS(SELECT FROM pg_catalog.pg_auth_members m WHERE m.member=r.oid OR m.roleid=r.oid))
            AND has_schema_privilege(current_user,'platform','USAGE')
            AND NOT has_database_privilege(current_user,current_database(),'CREATE')
            AND NOT has_schema_privilege(current_user,'public','CREATE')
            AND (SELECT count(*) FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname='integration' AND c.relname IN ('direct_action_outbox','direct_action_attempt','direct_action_worker_authority','direct_action_grants','direct_action_grant_audit','direct_action_reconciliation') AND c.relrowsecurity AND c.relforcerowsecurity)=6
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_namespace n WHERE n.nspname IN ('platform','integration','audit','crm','outbox')
              AND (has_schema_privilege(current_user,n.oid,'CREATE') OR pg_has_role(current_user,n.nspowner,'MEMBER')))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname IN ('platform','integration','audit','crm','outbox') AND c.relkind IN ('r','p','v','m','f')
              AND (pg_has_role(current_user,c.relowner,'MEMBER') OR has_table_privilege(current_user,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER') OR has_any_column_privilege(current_user,c.oid,'SELECT,INSERT,UPDATE,REFERENCES')))
            AND NOT EXISTS(SELECT FROM allowed a LEFT JOIN pg_catalog.pg_proc p ON p.oid=a.oid
              WHERE p.oid IS NULL OR NOT p.prosecdef OR NOT coalesce('search_path=pg_catalog'=ANY(p.proconfig),false)
                OR has_function_privilege('public',p.oid,'EXECUTE') OR NOT has_function_privilege(current_user,p.oid,'EXECUTE'))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
              WHERE n.nspname IN ('platform','integration','audit','crm','outbox') AND
              (pg_has_role(current_user,p.proowner,'MEMBER') OR (has_function_privilege(current_user,p.oid,'EXECUTE') AND p.oid NOT IN (SELECT oid FROM allowed WHERE oid IS NOT NULL))))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_proc p
              CROSS JOIN LATERAL pg_catalog.aclexplode(p.proacl) acl
              JOIN pg_catalog.pg_roles r ON r.oid=acl.grantee
              WHERE r.rolname=current_user AND acl.privilege_type='EXECUTE'
                AND p.oid NOT IN (SELECT oid FROM allowed WHERE oid IS NOT NULL))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
              WHERE n.nspname='pg_catalog' AND p.proname IN ('pg_read_file','pg_read_binary_file','pg_ls_dir','pg_stat_file',
                'lo_import','lo_export','pg_ls_logdir','pg_ls_waldir','pg_ls_archive_statusdir','pg_ls_tmpdir',
                'pg_ls_replslotdir','pg_ls_logicalmapdir','pg_ls_logicalsnapdir') AND has_function_privilege(current_user,p.oid,'EXECUTE'))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
              WHERE n.nspname NOT IN ('pg_catalog','information_schema') AND p.prosecdef
                AND has_schema_privilege(current_user,n.oid,'USAGE') AND has_function_privilege(current_user,p.oid,'EXECUTE')
                AND p.oid NOT IN (SELECT oid FROM allowed WHERE oid IS NOT NULL))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname NOT IN ('pg_catalog','information_schema') AND n.nspname NOT LIKE 'pg_toast%'
                AND n.nspname NOT LIKE 'pg_temp_%' AND c.relkind IN ('r','p','v','m','f')
                AND (pg_has_role(current_user,c.relowner,'MEMBER') OR has_table_privilege(current_user,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER') OR has_any_column_privilege(current_user,c.oid,'SELECT,INSERT,UPDATE,REFERENCES')))
          """,connection);
        if(await cmd.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("DIRECT_ACTION_WORKER_ROLE_INVALID");
    }
}
