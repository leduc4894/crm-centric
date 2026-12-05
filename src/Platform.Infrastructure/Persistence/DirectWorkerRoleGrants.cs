using Npgsql;

namespace Platform.Infrastructure.Persistence;

// Run only as the migration owner after the login and database CONNECT grant have been provisioned.
public static class DirectWorkerRoleGrants
{
    public static async Task ApplyAsync(NpgsqlConnection connection, string workerRole, string applicationRole, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workerRole) || string.IsNullOrWhiteSpace(applicationRole) || workerRole == applicationRole)
            throw new InvalidOperationException("DIRECT_WORKER_ROLE_INVALID");
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await ValidateAsync(connection, workerRole, ct);
        var role = new NpgsqlCommandBuilder().QuoteIdentifier(workerRole);
        await using var grant = new NpgsqlCommand($"""
            GRANT USAGE ON SCHEMA platform TO {role};
            GRANT EXECUTE ON FUNCTION platform.claim_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid),
              platform.publish_direct_credential(uuid,uuid,uuid,text,text,uuid,text),
              platform.retry_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid),
              platform.expire_direct_credential(uuid,uuid,uuid,uuid),
              platform.direct_credential_cleanup_slot(uuid,uuid,uuid),
              platform.direct_cleanup_candidates(uuid,uuid,uuid,integer),
              platform.direct_recovery_candidates(uuid,uuid,uuid,integer),
              platform.direct_recovery_metadata(uuid,uuid,uuid),
              platform.direct_recovery_terminal(uuid,uuid,uuid),
              platform.list_direct_worker_tenants(uuid,integer) TO {role};
            """, connection);
        await grant.ExecuteNonQueryAsync(ct);
        await ValidateAsync(connection, workerRole, ct);
        ct.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
    }

    public static Task ValidateAsync(NpgsqlConnection connection, string workerRole, CancellationToken ct) =>
        ValidateCoreAsync(connection, workerRole, false, ct);

    public static async Task ValidateSelfAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var identity = new NpgsqlCommand("SELECT current_user,session_user",connection);
        string role;
        await using (var row=await identity.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct) || row.GetString(0)!=row.GetString(1)) throw new InvalidOperationException("DIRECT_WORKER_ROLE_INVALID");
            role=row.GetString(0);
        }
        await ValidateCoreAsync(connection,role,true,ct);
        await using var required = new NpgsqlCommand("""
            SELECT has_schema_privilege(current_user,'platform','USAGE') AND coalesce(bool_and(p.oid IS NOT NULL AND has_function_privilege(current_user,p.oid,'EXECUTE')),false)
              FROM unnest(ARRAY[
                'platform.claim_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid)',
                'platform.publish_direct_credential(uuid,uuid,uuid,text,text,uuid,text)',
                'platform.retry_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid)',
                'platform.expire_direct_credential(uuid,uuid,uuid,uuid)',
                'platform.direct_credential_cleanup_slot(uuid,uuid,uuid)',
                'platform.direct_cleanup_candidates(uuid,uuid,uuid,integer)',
                'platform.direct_recovery_candidates(uuid,uuid,uuid,integer)',
                'platform.direct_recovery_metadata(uuid,uuid,uuid)',
                'platform.direct_recovery_terminal(uuid,uuid,uuid)',
                'platform.list_direct_worker_tenants(uuid,integer)']::text[]) AS names(signature)
              LEFT JOIN pg_catalog.pg_proc p ON p.oid=to_regprocedure(names.signature)
            """,connection);
        if (await required.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("DIRECT_WORKER_ROLE_INVALID");
    }

    private static async Task ValidateCoreAsync(NpgsqlConnection connection, string workerRole, bool self, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT FROM pg_catalog.pg_roles r WHERE r.rolname=@role AND (@self OR r.rolname<>current_user)
              AND r.rolcanlogin AND NOT r.rolsuper AND NOT r.rolbypassrls AND NOT r.rolcreaterole AND NOT r.rolcreatedb AND NOT r.rolreplication
              AND NOT EXISTS (SELECT FROM pg_catalog.pg_auth_members m WHERE m.member=r.oid OR m.roleid=r.oid))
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
                    'platform.claim_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid)'::regprocedure,
                    'platform.publish_direct_credential(uuid,uuid,uuid,text,text,uuid,text)'::regprocedure,
                    'platform.retry_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid)'::regprocedure,
                    'platform.expire_direct_credential(uuid,uuid,uuid,uuid)'::regprocedure,
                    'platform.direct_credential_cleanup_slot(uuid,uuid,uuid)'::regprocedure,
                    'platform.direct_cleanup_candidates(uuid,uuid,uuid,integer)'::regprocedure,
                    'platform.direct_recovery_candidates(uuid,uuid,uuid,integer)'::regprocedure,
                    'platform.direct_recovery_metadata(uuid,uuid,uuid)'::regprocedure,
                    'platform.direct_recovery_terminal(uuid,uuid,uuid)'::regprocedure,
                    'platform.list_direct_worker_tenants(uuid,integer)'::regprocedure))))
            """, connection);
        command.Parameters.AddWithValue("role", workerRole);
        command.Parameters.AddWithValue("self", self);
        if (await command.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("DIRECT_WORKER_ROLE_INVALID");
    }
}
