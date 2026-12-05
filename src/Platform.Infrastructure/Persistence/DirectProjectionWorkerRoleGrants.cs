using Npgsql;

namespace Platform.Infrastructure.Persistence;

internal static class DirectProjectionWorkerRoleGrants
{
    public static async Task ValidateSelfAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var identity = new NpgsqlCommand("SELECT current_user,session_user",connection);
        string role;
        await using (var row=await identity.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct) || row.GetString(0)!=row.GetString(1)) throw new InvalidOperationException("DIRECT_PROJECTION_ROLE_INVALID");
            role=row.GetString(0);
        }
        await ValidateCoreAsync(connection,role,true,ct);
        await using var required = new NpgsqlCommand("""
            SELECT has_schema_privilege(current_user,'platform','USAGE') AND coalesce(bool_and(p.oid IS NOT NULL AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND has_function_privilege(current_user,p.oid,'EXECUTE')),false)
              FROM unnest(ARRAY[
                'platform.list_direct_worker_tenants(uuid,integer)',
                'platform.claim_direct_projection(uuid,text,integer)',
                'platform.read_direct_projection(uuid,uuid,uuid)',
                'platform.publish_direct_projection(uuid,uuid,uuid,bytea,text,text)']::text[]) AS names(signature)
              LEFT JOIN pg_catalog.pg_proc p ON p.oid=to_regprocedure(names.signature)
            """,connection);
        if (await required.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("DIRECT_PROJECTION_ROLE_INVALID");
    }

    private static async Task ValidateCoreAsync(NpgsqlConnection connection, string workerRole, bool self, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT FROM pg_catalog.pg_roles r WHERE r.rolname=@role AND (@self OR r.rolname<>current_user)
              AND r.rolcanlogin AND NOT r.rolsuper AND NOT r.rolbypassrls AND NOT r.rolcreaterole AND NOT r.rolcreatedb AND NOT r.rolreplication
              AND NOT EXISTS (SELECT FROM pg_catalog.pg_auth_members m WHERE m.member=r.oid OR m.roleid=r.oid))
            AND (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='integration' AND c.relname IN ('direct_event_inbox','direct_event_projection_work','direct_projection_checkpoint') AND c.relrowsecurity AND c.relforcerowsecurity)=3
            AND NOT has_database_privilege(@role,current_database(),'CREATE')
            AND NOT has_schema_privilege(@role,'public','CREATE')
            AND NOT EXISTS (SELECT FROM pg_catalog.pg_namespace n WHERE n.nspname IN ('platform','integration','audit','crm','outbox')
              AND (has_schema_privilege(@role,n.oid,'CREATE') OR pg_has_role(@role,n.nspowner,'MEMBER')))
            AND NOT EXISTS (SELECT FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname IN ('platform','integration','audit','crm','outbox') AND c.relkind IN ('r','p','v','m','f')
                AND (pg_has_role(@role,c.relowner,'MEMBER') OR has_table_privilege(@role,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                  OR has_any_column_privilege(@role,c.oid,'SELECT,INSERT,UPDATE,REFERENCES')))
            AND NOT EXISTS (SELECT FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
              WHERE n.nspname IN ('platform','integration','audit','crm','outbox')
                AND (pg_has_role(@role,p.proowner,'MEMBER') OR
                  (has_function_privilege(@role,p.oid,'EXECUTE') AND p.oid NOT IN (
                    'platform.list_direct_worker_tenants(uuid,integer)'::regprocedure,
                    'platform.claim_direct_projection(uuid,text,integer)'::regprocedure,
                    'platform.read_direct_projection(uuid,uuid,uuid)'::regprocedure,
                    'platform.publish_direct_projection(uuid,uuid,uuid,bytea,text,text)'::regprocedure))))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_proc p
              CROSS JOIN LATERAL pg_catalog.aclexplode(p.proacl) acl JOIN pg_catalog.pg_roles r ON r.oid=acl.grantee
              WHERE r.rolname=@role AND acl.privilege_type='EXECUTE' AND p.oid NOT IN (
                'platform.list_direct_worker_tenants(uuid,integer)'::regprocedure,
                'platform.claim_direct_projection(uuid,text,integer)'::regprocedure,
                'platform.read_direct_projection(uuid,uuid,uuid)'::regprocedure,
                'platform.publish_direct_projection(uuid,uuid,uuid,bytea,text,text)'::regprocedure))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
              WHERE n.nspname='pg_catalog' AND p.proname IN ('pg_read_file','pg_read_binary_file','pg_ls_dir','pg_stat_file',
                'lo_import','lo_export','pg_ls_logdir','pg_ls_waldir','pg_ls_archive_statusdir','pg_ls_tmpdir',
                'pg_ls_replslotdir','pg_ls_logicalmapdir','pg_ls_logicalsnapdir') AND has_function_privilege(@role,p.oid,'EXECUTE'))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
              WHERE n.nspname NOT IN ('pg_catalog','information_schema') AND p.prosecdef
                AND has_schema_privilege(@role,n.oid,'USAGE') AND has_function_privilege(@role,p.oid,'EXECUTE')
                AND p.oid NOT IN ('platform.list_direct_worker_tenants(uuid,integer)'::regprocedure,
                  'platform.claim_direct_projection(uuid,text,integer)'::regprocedure,
                  'platform.read_direct_projection(uuid,uuid,uuid)'::regprocedure,
                  'platform.publish_direct_projection(uuid,uuid,uuid,bytea,text,text)'::regprocedure))
            AND NOT EXISTS(SELECT FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname NOT IN ('pg_catalog','information_schema') AND n.nspname NOT LIKE 'pg_toast%'
                AND n.nspname NOT LIKE 'pg_temp_%' AND c.relkind IN ('r','p','v','m','f')
                AND (pg_has_role(@role,c.relowner,'MEMBER') OR has_table_privilege(@role,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER') OR has_any_column_privilege(@role,c.oid,'SELECT,INSERT,UPDATE,REFERENCES')))
            """, connection);
        command.Parameters.AddWithValue("role", workerRole);
        command.Parameters.AddWithValue("self", self);
        if (await command.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("DIRECT_PROJECTION_ROLE_INVALID");
    }
}
