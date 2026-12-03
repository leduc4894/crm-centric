using Npgsql;

namespace Platform.Infrastructure.Persistence;

// Worker is trusted to use only authenticated tenant IDs and genuine downstream
// receipts. This validates separation, not the semantics of a future adapter.
internal static class DirectEventDispatchRoleGrants
{
    internal static async Task ValidateSelfAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
              SELECT FROM pg_roles login JOIN pg_roles worker ON worker.rolname='crm_direct_event_dispatch'
              WHERE login.rolname=session_user AND current_user=session_user
                AND login.rolcanlogin AND NOT login.rolsuper AND NOT login.rolbypassrls AND NOT login.rolcreatedb AND NOT login.rolcreaterole
                AND NOT worker.rolcanlogin AND NOT worker.rolsuper AND NOT worker.rolbypassrls
                AND pg_has_role(session_user,worker.oid,'MEMBER')
                AND (to_regrole('crm_direct_inbox_ingress') IS NULL OR NOT pg_has_role(session_user,to_regrole('crm_direct_inbox_ingress'),'MEMBER'))
                AND has_schema_privilege(session_user,'platform','USAGE')
                AND to_regprocedure('platform.dispatch_direct_event_claim(uuid,text,integer)') IS NOT NULL
                AND to_regprocedure('platform.dispatch_direct_event_payload(uuid,uuid,uuid,integer,uuid)') IS NOT NULL
                AND to_regprocedure('platform.dispatch_direct_event_complete(uuid,uuid,uuid,integer,uuid)') IS NOT NULL
                AND (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                  WHERE n.nspname='integration' AND c.relname IN ('direct_action_outbox','direct_action_attempt','direct_action_worker_authority','direct_action_grants','direct_action_grant_audit','direct_action_reconciliation','direct_connections','direct_event_inbox','direct_event_work','direct_inbox_rotation_audit','direct_event_projection_work','direct_projection_checkpoint')
                    AND c.relrowsecurity AND c.relforcerowsecurity)=(CASE WHEN EXISTS(SELECT FROM pg_class rc JOIN pg_namespace rn ON rn.oid=rc.relnamespace WHERE rn.nspname='integration' AND rc.relname='direct_action_reconciliation') THEN 12 WHEN to_regprocedure('integration.require_direct_action_worker(uuid)') IS NULL THEN 8 ELSE 11 END)
                AND NOT EXISTS (
                  SELECT FROM (VALUES
                    ('platform.dispatch_direct_event_claim(uuid,text,integer)'),
                    ('platform.dispatch_direct_event_payload(uuid,uuid,uuid,integer,uuid)'),
                    ('platform.dispatch_direct_event_complete(uuid,uuid,uuid,integer,uuid)')) AS x(signature)
                  JOIN pg_proc p ON p.oid=to_regprocedure(x.signature)
                  WHERE NOT has_function_privilege(session_user,p.oid,'EXECUTE')
                    OR has_function_privilege('public',p.oid,'EXECUTE')
                    OR NOT p.prosecdef OR ('search_path=pg_catalog'=ANY(p.proconfig)) IS DISTINCT FROM true)
                AND NOT EXISTS (
                  SELECT FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                  WHERE n.nspname NOT LIKE 'pg\_%' ESCAPE '\' AND n.nspname <> 'information_schema' AND p.prosecdef
                    AND p.oid NOT IN (
                      to_regprocedure('platform.dispatch_direct_event_claim(uuid,text,integer)'),
                      to_regprocedure('platform.dispatch_direct_event_payload(uuid,uuid,uuid,integer,uuid)'),
                      to_regprocedure('platform.dispatch_direct_event_complete(uuid,uuid,uuid,integer,uuid)'))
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
                        AND p.proname IN ('claim_direct_event_work','complete_direct_event_work','read_direct_event_lease_payload','purge_direct_event_payloads','backfill_direct_projection','enqueue_direct_projection','rotate_direct_inbox_payload')
                        AND has_function_privilege(r.rolname,p.oid,'EXECUTE'))))
            )
            """, connection);
        if (await command.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("DIRECT_DISPATCH_ROLE_INVALID");
    }
}
