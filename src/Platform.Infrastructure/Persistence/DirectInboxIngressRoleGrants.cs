using Npgsql;

namespace Platform.Infrastructure.Persistence;

// Read-only startup validation. Operators provision the role separately; this
// code never grants privileges or repairs a missing role automatically.
internal static class DirectInboxIngressRoleGrants
{
    internal static async Task ValidateSelfAsync(NpgsqlConnection connection,CancellationToken ct)
    {
        await using var command=new NpgsqlCommand("""
            SELECT EXISTS (
              SELECT FROM pg_roles login JOIN pg_roles ingress ON ingress.rolname='crm_direct_inbox_ingress'
              WHERE login.rolname=session_user AND current_user=session_user
                AND login.rolcanlogin AND NOT login.rolsuper AND NOT login.rolbypassrls AND NOT login.rolcreatedb AND NOT login.rolcreaterole
                AND NOT ingress.rolcanlogin AND NOT ingress.rolsuper AND NOT ingress.rolbypassrls
                AND pg_has_role(session_user,ingress.oid,'MEMBER')
                AND has_schema_privilege(session_user,'platform','USAGE')
                AND has_function_privilege(session_user,'platform.ingress_direct_inbox_probe(uuid,uuid,uuid,bigint,bytea,bytea,integer)','EXECUTE')
                AND has_function_privilege(session_user,'platform.ingress_direct_inbox_admit(uuid,uuid,uuid,bigint,uuid,bytea,bytea,integer,text)','EXECUTE')
                AND NOT has_function_privilege('public','platform.ingress_direct_inbox_probe(uuid,uuid,uuid,bigint,bytea,bytea,integer)','EXECUTE')
                AND NOT has_function_privilege('public','platform.ingress_direct_inbox_admit(uuid,uuid,uuid,bigint,uuid,bytea,bytea,integer,text)','EXECUTE')
                AND (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                  WHERE n.nspname='integration' AND c.relname IN ('direct_inbox_rotation_audit','direct_event_projection_work','direct_projection_checkpoint') AND c.relrowsecurity AND c.relforcerowsecurity)=3
                AND NOT EXISTS (
                  SELECT FROM pg_proc p WHERE p.oid IN (
                    'platform.ingress_direct_inbox_probe(uuid,uuid,uuid,bigint,bytea,bytea,integer)'::regprocedure,
                    'platform.ingress_direct_inbox_admit(uuid,uuid,uuid,bigint,uuid,bytea,bytea,integer,text)'::regprocedure)
                    AND (NOT p.prosecdef OR ('search_path=pg_catalog'=ANY(p.proconfig)) IS DISTINCT FROM true))
                AND NOT EXISTS (
                  SELECT FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                  WHERE n.nspname NOT LIKE 'pg\_%' ESCAPE '\' AND n.nspname <> 'information_schema' AND p.prosecdef
                    AND p.oid NOT IN (
                      to_regprocedure('platform.ingress_direct_inbox_probe(uuid,uuid,uuid,bigint,bytea,bytea,integer)'),
                      to_regprocedure('platform.ingress_direct_inbox_admit(uuid,uuid,uuid,bigint,uuid,bytea,bytea,integer,text)'))
                    AND EXISTS (SELECT FROM pg_roles executable_role
                      WHERE pg_has_role(session_user,executable_role.oid,'SET')
                        AND has_function_privilege(executable_role.oid,p.oid,'EXECUTE')))
                AND NOT EXISTS (
                  SELECT FROM pg_roles r WHERE pg_has_role(session_user,r.oid,'SET') AND (
                    r.rolsuper OR r.rolbypassrls OR r.rolcreatedb OR r.rolcreaterole OR (r.rolcanlogin AND r.rolname <> session_user) OR
                    has_database_privilege(r.rolname,current_database(),'CREATE') OR EXISTS (
                      SELECT FROM pg_namespace n WHERE n.nspname IN ('public','platform','crm','integration','audit','outbox')
                        AND (has_schema_privilege(r.rolname,n.oid,'CREATE') OR pg_has_role(r.rolname,n.nspowner,'MEMBER')))
                    OR EXISTS (
                      SELECT FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                      WHERE n.nspname IN ('platform','crm','integration','audit','outbox') AND c.relkind IN ('r','p','v','m','f')
                        AND (pg_has_role(r.rolname,c.relowner,'MEMBER') OR
                          has_table_privilege(r.rolname,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER,MAINTAIN') OR
                          has_any_column_privilege(r.rolname,c.oid,'SELECT,INSERT,UPDATE,REFERENCES')))
                    OR EXISTS (
                      SELECT FROM pg_proc p WHERE p.pronamespace=to_regnamespace('integration')
                        AND p.proname IN ('probe_direct_inbox','admit_direct_inbox','lock_direct_inbox_authority','backfill_direct_projection','enqueue_direct_projection','rotate_direct_inbox_payload')
                        AND has_function_privilege(r.rolname,p.oid,'EXECUTE'))))
            )
            """,connection);
        if(await command.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("DIRECT_INGRESS_ROLE_INVALID");
    }
}
