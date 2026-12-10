using Npgsql;

namespace Platform.Infrastructure.Persistence;

// A read-only check executable by the application login itself. The complete
// cross-platform privilege audit still belongs to the migration/operator role.
internal static class DirectInboxAppRoleGrants
{
    internal static async Task ValidateSelfAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
              SELECT FROM pg_roles login
              WHERE login.rolname=session_user AND current_user=session_user
                AND login.rolcanlogin AND NOT login.rolsuper AND NOT login.rolbypassrls
                AND NOT login.rolcreatedb AND NOT login.rolcreaterole
                AND NOT pg_has_role(session_user,'crm_direct_inbox_ingress','MEMBER')
                AND (to_regrole('crm_direct_event_dispatch') IS NULL OR NOT pg_has_role(session_user,to_regrole('crm_direct_event_dispatch'),'MEMBER'))
            ) AND (
              SELECT count(*)=11 AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),false)
              FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname='integration' AND c.relname IN (
                'direct_connections','direct_credential_bindings','direct_credential_operations',
                'direct_event_catalog','direct_event_inbox','direct_event_work','direct_event_projection_work','direct_projection_checkpoint','direct_inbox_rotation_audit',
                'direct_event_subscription_revision','direct_event_subscriptions')
            ) AND NOT EXISTS (
              SELECT FROM pg_roles r WHERE pg_has_role(session_user,r.oid,'SET') AND (
                r.rolsuper OR r.rolbypassrls OR r.rolcreatedb OR r.rolcreaterole OR (r.rolcanlogin AND r.rolname <> session_user) OR
                has_database_privilege(r.rolname,current_database(),'CREATE') OR
                EXISTS (SELECT FROM pg_namespace n WHERE n.nspname IN ('public','platform','crm','integration','audit','outbox')
                  AND (has_schema_privilege(r.rolname,n.oid,'CREATE') OR pg_has_role(r.rolname,n.nspowner,'MEMBER'))) OR
                EXISTS (SELECT FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                  WHERE n.nspname='integration' AND c.relname IN (
                    'direct_connections','direct_credential_bindings','direct_credential_operations',
                    'direct_event_catalog','direct_event_inbox','direct_event_work','direct_event_projection_work','direct_projection_checkpoint',
                    'direct_event_subscription_revision','direct_event_subscriptions','direct_inbox_dedup_authority','direct_inbox_rotation_audit')
                    AND (pg_has_role(r.rolname,c.relowner,'MEMBER') OR
                      has_table_privilege(r.rolname,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER,MAINTAIN') OR
                      has_any_column_privilege(r.rolname,c.oid,'SELECT,INSERT,UPDATE,REFERENCES'))) OR
                EXISTS (SELECT FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                  WHERE ((n.nspname='integration' AND p.proname IN ('probe_direct_inbox','admit_direct_inbox','lock_direct_inbox_authority','backfill_direct_projection','enqueue_direct_projection','rotate_direct_inbox_payload')) OR
                    (n.nspname='platform' AND p.proname IN ('ingress_direct_inbox_probe','ingress_direct_inbox_admit','dispatch_direct_event_claim','dispatch_direct_event_payload','dispatch_direct_event_complete','claim_direct_projection','read_direct_projection','publish_direct_projection')))
                    AND (pg_has_role(r.rolname,p.proowner,'MEMBER') OR has_function_privilege(r.rolname,p.oid,'EXECUTE')))
              )
            ) AND NOT EXISTS (
              SELECT FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
              WHERE n.nspname='platform' AND p.proname IN ('lookup_direct_inbound_binding','read_direct_inbox_dedup_authority')
                AND (NOT p.prosecdef OR ('search_path=pg_catalog'=ANY(p.proconfig)) IS DISTINCT FROM true OR
                     has_function_privilege('public',p.oid,'EXECUTE') OR NOT has_function_privilege(session_user,p.oid,'EXECUTE'))
            ) AND to_regprocedure('platform.lookup_direct_inbound_binding(uuid,text)') IS NOT NULL
              AND to_regprocedure('platform.read_direct_inbox_dedup_authority()') IS NOT NULL
            """, connection);
        if (await command.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("DIRECT_INGRESS_ROLE_INVALID");
    }
}
