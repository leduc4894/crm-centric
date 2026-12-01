using Npgsql;

namespace Platform.Infrastructure.Local;

public static partial class LocalDatabaseBootstrap
{
    // Runbook signatures are deliberately fixed. No role or SQL comes from configuration.
    private static readonly Dictionary<string, string[]> WorkloadFunctions = new()
    {
        ["crm_discovery"] = ["claim_install_discovery(uuid)", "discovery_anchors(text)",
            "reject_install_discovery(uuid,uuid,bigint,uuid,text,uuid,boolean)",
            "publish_install_discovery(uuid,uuid,bigint,uuid,bytea,jsonb,text,text,bytea,bigint,text,text,bytea,uuid)"],
        ["crm_approval"] = ["approval_evidence(uuid,uuid,bigint,text,text)",
            "commit_install_approval(uuid,uuid,bigint,text,text,bytea,text[],text,text,bytea,bytea,text,text,bigint,bytea,bytea,uuid)"],
        ["crm_proof"] = ["confirm_pending_proof_key(uuid,uuid,uuid,uuid,bytea,uuid)"],
        ["crm_reconcile"] = ["reconcile_publisher_revocation(uuid)"],
        ["crm_prepare"] = ["initial_challenge_preparation(uuid,uuid)", "seal_initial_challenge(uuid,uuid,uuid,uuid,bytea,uuid[],bytea[])"],
        ["crm_dispatch"] = ["reserve_initial_challenge(uuid,uuid)", "initial_challenge_evidence(uuid,uuid,uuid)",
            "finish_initial_challenge(uuid,uuid,uuid,text,integer,uuid)", "consume_initial_challenge(uuid,uuid,uuid,bytea,uuid)",
            "initial_challenge_result(uuid,uuid,uuid)"],
        ["crm_restart"] = ["restart_initial_challenge(uuid,uuid,uuid,uuid,bytea,uuid)"]
    };

    private static string WorkloadRolePredicate => "rolname IN (" + string.Join(',', WorkloadFunctions.Keys.Select(Literal)) + ")";

    private static async Task VerifyOrCreateWorkloads(NpgsqlConnection target, Dictionary<string, string> passwords,
        bool registered, CancellationToken token)
    {
        await Execute(target, SuppressStatementLogging, token);
        await using var transaction = await target.BeginTransactionAsync(token);
        if (!await Scalar<bool>(target, """SELECT to_regclass('platform."__EFMigrationsHistory"') IS NOT NULL""", token)
            || !await Scalar<bool>(target, """
                SELECT EXISTS(SELECT FROM platform."__EFMigrationsHistory" WHERE "MigrationId"='20261201035000_InstallationDisable')
                """, token))
            throw new LocalSecretStateMismatchException();
        if (!registered)
        {
            if (await Scalar<bool>(target, $"SELECT EXISTS(SELECT FROM pg_roles WHERE {WorkloadRolePredicate})", token))
                throw new LocalSecretStateMismatchException();
            await Execute(target, "CREATE SCHEMA _local_workloads; REVOKE ALL ON SCHEMA _local_workloads FROM PUBLIC", token);
        }
        if (!await Scalar<bool>(target, """
            SELECT nspowner=current_user::regrole AND NOT EXISTS(
                SELECT FROM aclexplode(nspacl) WHERE grantee<>nspowner)
            FROM pg_namespace WHERE nspname='_local_workloads'
            """, token)) throw new LocalSecretStateMismatchException();

        foreach (var (role, routines) in WorkloadFunctions)
        {
            var signatures = routines.Select(f => "platform." + f).ToArray();
            if (!registered)
            {
                await Execute(target, $"CREATE ROLE {role} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD {Literal(passwords[role])}", token);
                await Execute(target, $"GRANT CONNECT ON DATABASE crm TO {role}; GRANT USAGE ON SCHEMA platform TO {role}; GRANT EXECUTE ON FUNCTION {string.Join(',', signatures)} TO {role}", token);
            }
            await using var check = new NpgsqlCommand("""
                WITH expected AS (SELECT to_regprocedure(signature)::oid AS oid FROM unnest(@signatures) AS signature)
                SELECT rolcanlogin AND NOT (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls)
                  AND NOT EXISTS(SELECT FROM expected WHERE oid IS NULL)
                  AND NOT EXISTS(SELECT FROM pg_auth_members WHERE member=r.oid OR roleid=r.oid)
                  AND has_database_privilege(r.oid,d.oid,'CONNECT')
                  AND NOT has_database_privilege(r.oid,d.oid,'CREATE,TEMPORARY,CONNECT WITH GRANT OPTION')
                  AND EXISTS(SELECT FROM pg_namespace n, LATERAL aclexplode(n.nspacl) a
                      WHERE n.nspname='platform' AND a.grantee=r.oid AND a.privilege_type='USAGE')
                  AND NOT EXISTS(SELECT FROM pg_namespace n, LATERAL aclexplode(n.nspacl) a
                      WHERE n.nspname='platform' AND a.grantee=0)
                  AND NOT has_schema_privilege(r.oid,'platform','CREATE,USAGE WITH GRANT OPTION')
                  AND NOT EXISTS(SELECT FROM pg_namespace n WHERE nspname !~ '^pg_' AND nspname NOT IN ('information_schema','platform')
                      AND has_schema_privilege(r.oid,n.oid,'USAGE,CREATE'))
                  AND NOT EXISTS(SELECT FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                      WHERE n.nspname='platform' AND (
                          has_function_privilege(r.oid,p.oid,'EXECUTE') <> (p.oid IN (SELECT oid FROM expected))
                          OR has_function_privilege(r.oid,p.oid,'EXECUTE WITH GRANT OPTION')
                          OR p.oid IN (SELECT oid FROM expected) AND (p.proowner<>'crm_migrator'::regrole
                              OR EXISTS (SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) WHERE grantee=0)
                              OR has_function_privilege('crm_app',p.oid,'EXECUTE'))))
                  AND NOT EXISTS(SELECT FROM pg_class c WHERE c.relnamespace='platform'::regnamespace
                      AND (has_table_privilege(r.oid,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER,MAINTAIN')
                        OR has_any_column_privilege(r.oid,c.oid,'SELECT,INSERT,UPDATE,REFERENCES')))
                  AND NOT EXISTS(SELECT FROM pg_shdepend s WHERE s.refclassid='pg_authid'::regclass AND s.refobjid=r.oid
                      AND NOT (s.deptype='a' AND (
                          s.classid='pg_database'::regclass AND s.objid=d.oid
                          OR s.dbid=d.oid AND (s.classid='pg_namespace'::regclass AND s.objid='platform'::regnamespace
                              OR s.classid='pg_proc'::regclass AND s.objid IN (SELECT oid FROM expected)))))
                FROM pg_roles r JOIN pg_database d ON d.datname=current_database() WHERE rolname=@role
                """, target, transaction);
            check.Parameters.AddWithValue("signatures", signatures);
            check.Parameters.AddWithValue("role", role);
            if (await check.ExecuteScalarAsync(token) is not true) throw new LocalSecretStateMismatchException();
        }
        await transaction.CommitAsync(token);
    }
}
