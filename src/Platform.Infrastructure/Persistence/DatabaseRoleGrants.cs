using Npgsql;
using Platform.Infrastructure.Integration;

namespace Platform.Infrastructure.Persistence;

public static class DatabaseRoleGrants
{
    private static readonly string[] WorkerFunctions =
    [
        "platform.claim_installation_work(uuid)", "platform.heartbeat_installation_work(uuid,uuid,bigint)",
        "platform.fail_installation_work(uuid,uuid,bigint,text)", "platform.expire_installation_work(uuid)",
        "platform.list_installation_work_tenants(uuid,integer)"
    ];
    private static readonly string[] RuntimeFunctions =
    [
        .. WorkerFunctions,
        "platform.lock_installation_trust()", "platform.lock_installation_actor(uuid,uuid)",
        "platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text)",
        "platform.bootstrap_sensitive_logging_safe()", "platform.issue_installation_bootstrap_capability(uuid,uuid,bigint,text,text,uuid,bytea)",
        "platform.consume_installation_bootstrap_capability(uuid,uuid,uuid,bigint,text,text,uuid,bytea)", "platform.get_installation_work_source(uuid,uuid,bigint)",
        "platform.get_installation_schema_candidate(uuid,uuid,bigint)", "platform.claim_installation_schema_work(uuid)",
        "platform.heartbeat_installation_schema_work(uuid,uuid,bigint)", "platform.fail_installation_schema_work(uuid,uuid,bigint,text)",
        "platform.expire_installation_schema_work(uuid)", "platform.issue_installation_schema_permit(uuid,uuid,bigint,text,bytea,text,bigint,uuid,bytea)",
        "platform.consume_installation_schema_permit(uuid,uuid,uuid,bigint,bytea,uuid,bytea)",
        "platform.store_installation_schemas(uuid,uuid,bigint,text,bigint,text[],text[],text[],bytea[])",
        "platform.get_installation_schema_correlation(uuid,uuid,bigint)",
        "platform.peek_installation_consent_request(uuid)", "platform.finish_installation_consent_request(uuid,uuid,text)",
        "platform.lock_installation_consent_actors(uuid,uuid,text,text)", "platform.lock_installation_consent_proof(uuid,uuid)",
        "platform.store_reverified_installation_consent(uuid,uuid,text,text,bigint,text,text[],uuid,bigint)",
        "platform.peek_installation_approval_request(uuid)", "platform.finish_installation_approval_request(uuid,uuid,text)",
        "platform.lock_installation_approval_proof(uuid,uuid,text,text)", "platform.store_installation_approval(uuid,uuid,text,text,bigint,text,text[],text[],text[],uuid,bigint)"
    ];
    private static readonly string[] GateFunctions =
    [
        "platform.get_installation_action_actor(uuid,uuid,uuid)",
        "platform.lock_installation_action_proof(uuid,uuid,text,text)",
        "platform.get_installation_action_approval(uuid,uuid,text,text,uuid)",
        "platform.gate_lock_installation_trust()", "platform.gate_sensitive_logging_safe()", "platform.lock_integration_receiver_trust()",
        "platform.reserve_integration_authorization_check_v3(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,timestamptz,timestamptz,uuid)"
    ];
    private static readonly string[] DisableFunctions =
    [
        "platform.list_installation_disable_tenants(uuid,integer)", "platform.peek_installation_disable(uuid)",
        "platform.claim_installation_disable(uuid,uuid,bigint)",
        "platform.mark_installation_issuer_revoked(uuid,uuid,bigint,uuid)",
        "platform.record_installation_vault_binding_verified(uuid,uuid,bigint,uuid,uuid,text)",
        "platform.begin_installation_vault_disable(uuid,uuid,bigint,uuid,uuid)",
        "platform.mark_installation_vault_retired(uuid,uuid,bigint,uuid,uuid)",
        "platform.get_disable_issuer_secret(uuid,uuid,bigint)", "platform.advance_disable_issuer_secret(uuid,uuid,bigint,uuid,text,text)",
        "platform.finish_installation_disable(uuid,uuid,bigint)"
    ];
    private static readonly string[] PreparationRetirementFunctions = [
        "platform.next_preparation_retirement(uuid,uuid,bigint)",
        "platform.record_preparation_retirement(uuid,uuid,bigint,uuid,uuid,uuid,text,text,text)"
    ];
    internal static Task ApplyPreparationRetirementAsync(NpgsqlConnection connection,string role,string appRole,CancellationToken ct) =>
        ApplyInstallationRuntimeCoreAsync(connection,role,appRole,null,ct,PreparationRetirementFunctions);
    internal static Task ValidatePreparationRetirementAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,string role,string appRole,CancellationToken ct) =>
        ValidateInstallationWorkerCoreAsync(connection,transaction,role,appRole,true,true,PreparationRetirementFunctions,ct);

    private static readonly string[] IssuerObservationFunctions=["platform.read_primary_issuer_observation(uuid,bytea,bytea)",
        "platform.read_complete_issuer_observation(uuid,bytea,bytea)"];
    internal static Task ApplyIssuerObservationAsync(NpgsqlConnection connection,string role,string appRole,CancellationToken ct) =>
        ApplyInstallationRuntimeCoreAsync(connection,role,appRole,null,ct,IssuerObservationFunctions);
    internal static Task ValidateIssuerObservationAsync(NpgsqlConnection connection,NpgsqlTransaction tx,string role,string appRole,bool self,CancellationToken ct) =>
        ValidateInstallationWorkerCoreAsync(connection,tx,role,appRole,true,self,IssuerObservationFunctions,ct);

    private static readonly string[] ChallengeAuthorityFunctions=[
        "platform.issue_delegated_installation_challenge(uuid,bytea,bytea,uuid,bytea)",
        "platform.inspect_delegated_challenge_response(uuid,bytea,bytea,uuid,bytea)",
        "platform.claim_delegated_challenge_egress(uuid,bytea,bytea,uuid,bytea,text,bytea)",
        "platform.claim_delegated_health_egress(uuid,bytea,bytea,uuid,bytea,text,bytea)"
    ];
    internal static Task ApplyChallengeAuthorityAsync(NpgsqlConnection connection,string role,string appRole,CancellationToken ct) =>
        ApplyInstallationRuntimeCoreAsync(connection,role,appRole,null,ct,ChallengeAuthorityFunctions);
    internal static Task ValidateChallengeAuthorityAsync(NpgsqlConnection connection,NpgsqlTransaction tx,string role,string appRole,bool self,CancellationToken ct) =>
        ValidateInstallationWorkerCoreAsync(connection,tx,role,appRole,true,self,ChallengeAuthorityFunctions,ct);

    private static readonly string[] IssuerClaimantFunctions = ["platform.claim_bound_issuer_preparation(uuid)"];
    private static readonly string[] IssuerAuthorityReaderFunctions = ["platform.resolve_issuer_authority_lease(uuid,uuid,uuid,bigint,bytea)"];

    internal static Task ApplyIssuerAuthorityClaimantAsync(NpgsqlConnection connection,string role,string applicationRole,CancellationToken ct) =>
        ApplyInstallationRuntimeCoreAsync(connection,role,applicationRole,null,ct,IssuerClaimantFunctions);

    internal static Task ApplyIssuerAuthorityReaderAsync(NpgsqlConnection connection,string role,string applicationRole,CancellationToken ct) =>
        ApplyInstallationRuntimeCoreAsync(connection,role,applicationRole,null,ct,IssuerAuthorityReaderFunctions);

    internal static Task ValidateIssuerAuthorityReaderAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,string role,string applicationRole,CancellationToken ct) =>
        ValidateInstallationWorkerCoreAsync(connection,transaction,role,applicationRole,true,true,IssuerAuthorityReaderFunctions,ct);

    private static readonly string[] BoundIssuerWrites = [
        "platform.lookup_issuer_preparation_execution(uuid,uuid,uuid,bigint,bytea)",
        "platform.create_bound_issuer_intent(uuid,uuid,uuid,bigint,bytea,uuid,text,text,text,text,text,text[],uuid)",
        "platform.advance_bound_issuer_intent(uuid,uuid,uuid,bigint,bytea,uuid,text,text,text)",
        "platform.confirm_bound_issuer_preparation(uuid,uuid,uuid,bigint,bytea,uuid[],uuid)"
    ];
    private static readonly string[] IssuerExecutorFunctions = [
        ..BoundIssuerWrites, "platform.issuer_lock_installation_trust()", "platform.lock_installation_activation_proof(uuid,uuid,text,text)",
        "platform.get_installation_activation_approval(uuid,uuid,text,text)", "platform.get_installation_credential_intent(uuid,uuid,uuid,bigint,text,text)",
        "platform.get_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,text)"
    ];
    internal static Task ApplyIssuerAuthorityExecutorAsync(NpgsqlConnection connection,string role,string applicationRole,CancellationToken ct) =>
        ApplyInstallationRuntimeCoreAsync(connection,role,applicationRole,null,ct,IssuerExecutorFunctions);
    internal static Task ValidateIssuerAuthorityExecutorAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,string role,string applicationRole,CancellationToken ct) =>
        ValidateInstallationWorkerCoreAsync(connection,transaction,role,applicationRole,true,true,IssuerExecutorFunctions,ct);

    private static readonly string[] IssuerFunctions =
    [
        "platform.issuer_lock_installation_trust()", "platform.lock_installation_activation_proof(uuid,uuid,text,text)",
        "platform.list_issuer_preparation_tenants(uuid,integer)", "platform.claim_issuer_preparation(uuid)",
        "platform.finish_issuer_preparation(uuid,uuid,uuid,bigint,text,text,text[])", "platform.release_issuer_preparation(uuid,uuid,bigint)",
        "platform.get_installation_activation_approval(uuid,uuid,text,text)",
        "platform.heartbeat_installation_activation_work(uuid,uuid,bigint)",
        "platform.get_installation_credential_intent(uuid,uuid,uuid,bigint,text,text)",
        "platform.create_installation_credential_intent(uuid,uuid,uuid,bigint,text,text,uuid,uuid,text,uuid)",
        "platform.begin_installation_credential_write(uuid,uuid,bigint)", "platform.finish_installation_credential_write(uuid,uuid,bigint,bigint)",
        "platform.get_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,text)",
        "platform.create_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,uuid,text,text,text,text,text,text[],uuid)",
        "platform.advance_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,uuid,text,text,text)"
    ];

    internal static async Task ApplyInstallationIssuerRuntimeAsync(NpgsqlConnection connection,string roleName,string applicationRole,CancellationToken cancellationToken)
    {
        await using var transaction=await connection.BeginTransactionAsync(cancellationToken);
        await ValidateInstallationWorkerCoreAsync(connection,transaction,roleName,applicationRole,false,false,IssuerFunctions,cancellationToken);
        var role=new NpgsqlCommandBuilder().QuoteIdentifier(roleName);
        await using var command=new NpgsqlCommand($"GRANT USAGE ON SCHEMA platform TO {role}; GRANT EXECUTE ON FUNCTION {string.Join(", ",IssuerFunctions)} TO {role}",connection,transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await ValidateInstallationWorkerCoreAsync(connection,transaction,roleName,applicationRole,true,false,IssuerFunctions,cancellationToken);
        try { await transaction.CommitAsync(cancellationToken); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",Guid.NewGuid(),error); }
    }

    internal static Task ValidateInstallationIssuerRuntimeSelfAsync(NpgsqlConnection connection,string roleName,string applicationRole,CancellationToken cancellationToken) =>
        ValidateInstallationWorkerCoreAsync(connection,null,roleName,applicationRole,true,true,IssuerFunctions,cancellationToken);

    // Grant only to an isolated worker with independently protected issuer and
    // Vault credentials. These functions accept trusted worker attestations.
    internal static async Task ApplyInstallationDisableRuntimeAsync(NpgsqlConnection connection,string roleName,string applicationRole,CancellationToken cancellationToken)
    {
        await using var transaction=await connection.BeginTransactionAsync(cancellationToken);
        await ValidateInstallationWorkerCoreAsync(connection,transaction,roleName,applicationRole,false,false,DisableFunctions,cancellationToken);
        var role=new NpgsqlCommandBuilder().QuoteIdentifier(roleName);
        await using var command=new NpgsqlCommand($"GRANT USAGE ON SCHEMA platform TO {role}; GRANT EXECUTE ON FUNCTION {string.Join(", ",DisableFunctions)} TO {role}",connection,transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await ValidateInstallationWorkerCoreAsync(connection,transaction,roleName,applicationRole,true,false,DisableFunctions,cancellationToken);
        try { await transaction.CommitAsync(cancellationToken); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",Guid.NewGuid(),error); }
    }

    internal static Task ValidateInstallationDisableRuntimeSelfAsync(NpgsqlConnection connection,string roleName,string applicationRole,CancellationToken cancellationToken) =>
        ValidateInstallationWorkerCoreAsync(connection,null,roleName,applicationRole,true,true,DisableFunctions,cancellationToken);

    // Narrow DB capability only; the caller must independently prove runtime,
    // credentials, issuer, receiver and TLS configuration before enabling a gate.
    internal static async Task ApplyIntegrationGateRuntimeAsync(NpgsqlConnection connection,string gateRole,string applicationRole,CancellationToken cancellationToken)
    {
        await using var transaction=await connection.BeginTransactionAsync(cancellationToken);
        await ValidateInstallationWorkerCoreAsync(connection,transaction,gateRole,applicationRole,false,false,GateFunctions,cancellationToken);
        var role=new NpgsqlCommandBuilder().QuoteIdentifier(gateRole);
        await using var command=new NpgsqlCommand($"GRANT USAGE ON SCHEMA platform TO {role}; GRANT EXECUTE ON FUNCTION {string.Join(", ",GateFunctions)} TO {role}",connection,transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await ValidateInstallationWorkerCoreAsync(connection,transaction,gateRole,applicationRole,true,false,GateFunctions,cancellationToken);
        try { await transaction.CommitAsync(cancellationToken); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",Guid.NewGuid(),error); }
    }

    internal static Task ValidateIntegrationGateRuntimeSelfAsync(NpgsqlConnection connection,string gateRole,string applicationRole,CancellationToken cancellationToken) =>
        ValidateInstallationWorkerCoreAsync(connection,null,gateRole,applicationRole,true,true,GateFunctions,cancellationToken);
    public static async Task ApplyInstallationWorkerAsync(NpgsqlConnection connection, string workerRole, string applicationRole, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ValidateInstallationWorkerCoreAsync(connection, transaction, workerRole, applicationRole, false, false, WorkerFunctions, cancellationToken);
        var role = new NpgsqlCommandBuilder().QuoteIdentifier(workerRole);
        await using var command = new NpgsqlCommand($"GRANT USAGE ON SCHEMA platform TO {role}; GRANT EXECUTE ON FUNCTION platform.claim_installation_work(uuid), platform.heartbeat_installation_work(uuid,uuid,bigint), platform.fail_installation_work(uuid,uuid,bigint,text), platform.expire_installation_work(uuid), platform.list_installation_work_tenants(uuid,integer) TO {role}", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await ValidateInstallationWorkerCoreAsync(connection, transaction, workerRole, applicationRole, true, false, WorkerFunctions, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public static Task ValidateInstallationWorkerAsync(NpgsqlConnection connection, string workerRole, string applicationRole, CancellationToken cancellationToken) =>
        ValidateInstallationWorkerCoreAsync(connection, null, workerRole, applicationRole, true, false, WorkerFunctions, cancellationToken);

    public static Task ValidateInstallationWorkerSelfAsync(NpgsqlConnection connection, string workerRole, string applicationRole, CancellationToken cancellationToken) =>
        ValidateInstallationWorkerCoreAsync(connection, null, workerRole, applicationRole, true, true, WorkerFunctions, cancellationToken);

    // Not wired to deployment. The caller must establish an isolated trusted process,
    // credential and trusted function definitions, and serialize administrative ACL
    // changes externally. These snapshot checks alone cannot provide those guarantees.
    internal static Task ApplyInstallationRuntimeAsync(NpgsqlConnection connection, string workerRole, string applicationRole, CancellationToken cancellationToken) =>
        ApplyInstallationRuntimeCoreAsync(connection,workerRole,applicationRole,null,cancellationToken);

    internal static Task ApplyInstallationRuntimeAsync(NpgsqlConnection connection, string workerRole, string applicationRole,
        Func<NpgsqlConnection,NpgsqlTransaction,CancellationToken,Task> afterGrant, CancellationToken cancellationToken) =>
        ApplyInstallationRuntimeCoreAsync(connection,workerRole,applicationRole,afterGrant,cancellationToken);

    private static async Task ApplyInstallationRuntimeCoreAsync(NpgsqlConnection connection, string workerRole, string applicationRole,
        Func<NpgsqlConnection,NpgsqlTransaction,CancellationToken,Task>? afterGrant, CancellationToken cancellationToken,string[]? permittedFunctions=null)
    {
        var functions=permittedFunctions ?? RuntimeFunctions;
        await using var transaction=await connection.BeginTransactionAsync(cancellationToken);
        await ValidateInstallationWorkerCoreAsync(connection,transaction,workerRole,applicationRole,false,false,functions,cancellationToken);
        var role=new NpgsqlCommandBuilder().QuoteIdentifier(workerRole);
        await using var command=new NpgsqlCommand($"GRANT USAGE ON SCHEMA platform TO {role}; GRANT EXECUTE ON FUNCTION {string.Join(", ",functions)} TO {role}",connection,transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (afterGrant is not null) await afterGrant(connection,transaction,cancellationToken);
        await ValidateInstallationWorkerCoreAsync(connection,transaction,workerRole,applicationRole,true,false,functions,cancellationToken);
        try { await transaction.CommitAsync(cancellationToken); }
        catch (Exception error) { throw new BootstrapProcessingException("INSTALL_COMMIT_UNKNOWN",Guid.NewGuid(),error); }
    }

    // Checks database privileges only. It neither proves credential/process isolation nor grants or registers a runtime.
    public static Task ValidateInstallationRuntimePrivilegesSelfAsync(NpgsqlConnection connection, string workerRole, string applicationRole, CancellationToken cancellationToken) =>
        ValidateInstallationWorkerCoreAsync(connection, null, workerRole, applicationRole, true, true, RuntimeFunctions, cancellationToken);

    private static async Task ValidateInstallationWorkerCoreAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string workerRole, string applicationRole, bool requireGrants, bool self, string[] functions, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            WITH allowed AS (SELECT to_regprocedure(signature) AS oid FROM unnest(@functions::text[]) AS signature)
            SELECT EXISTS (
              SELECT FROM pg_roles r WHERE r.rolname=@worker AND r.rolname<>@app
                AND ((@self AND r.rolname=current_user AND r.rolname=session_user) OR (NOT @self AND r.rolname<>current_user))
                AND (NOT @runtime OR @self OR current_user=(SELECT pg_get_userbyid(nspowner) FROM pg_namespace WHERE nspname='platform'))
                AND r.rolcanlogin AND NOT r.rolsuper AND NOT r.rolbypassrls AND NOT r.rolcreaterole AND NOT r.rolcreatedb AND NOT r.rolreplication
                AND NOT EXISTS (SELECT FROM pg_auth_members m WHERE m.member=r.oid)
                AND NOT EXISTS (SELECT FROM pg_auth_members m WHERE m.roleid=r.oid)
                AND NOT pg_has_role(@app,r.oid,'MEMBER') AND NOT pg_has_role(r.oid,@app,'MEMBER')
                AND has_database_privilege(r.oid,current_database(),'CONNECT') AND NOT has_database_privilege(r.oid,current_database(),'CREATE')
                AND NOT EXISTS (SELECT FROM pg_namespace n WHERE (n.nspname IN ('public','platform','crm','audit','outbox')
                      OR (@runtime AND n.nspname<>'information_schema' AND left(n.nspname,3)<>'pg_'))
                    AND (has_schema_privilege(r.oid,n.oid,'CREATE') OR pg_has_role(r.oid,n.nspowner,'MEMBER')))
                AND NOT EXISTS (SELECT FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE (n.nspname IN ('platform','crm','audit','outbox')
                      OR (@runtime AND n.nspname<>'information_schema' AND left(n.nspname,3)<>'pg_'))
                      AND (pg_has_role(r.oid,c.relowner,'MEMBER') OR has_table_privilege(r.oid,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                        OR has_any_column_privilege(r.oid,c.oid,'SELECT,INSERT,UPDATE,REFERENCES')))
                AND NOT EXISTS (SELECT FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE (n.nspname IN ('platform','crm','audit','outbox')
                      OR (@runtime AND n.nspname<>'information_schema' AND left(n.nspname,3)<>'pg_'))
                      AND p.oid NOT IN (SELECT oid FROM allowed WHERE oid IS NOT NULL)
                      AND (pg_has_role(r.oid,p.proowner,'MEMBER') OR has_function_privilege(r.oid,p.oid,'EXECUTE')))
                AND (SELECT count(*)=cardinality(@functions::text[]) AND bool_and(p.prosecdef AND NOT pg_has_role(r.oid,p.proowner,'MEMBER') AND ((CASE WHEN p.oid IN (SELECT to_regprocedure(sig) FROM unnest(@hardened::text[]) sig) THEN 'search_path=pg_catalog, pg_temp' ELSE 'search_path=pg_catalog' END)=ANY(p.proconfig)) IS TRUE
                    AND NOT has_function_privilege('public',p.oid,'EXECUTE')
                    AND NOT has_function_privilege(r.oid,p.oid,'EXECUTE WITH GRANT OPTION')
                    AND (NOT @runtime OR (p.proowner=(SELECT nspowner FROM pg_namespace WHERE nspname='platform')
                        AND NOT EXISTS (SELECT FROM pg_auth_members owner_members WHERE owner_members.roleid=p.proowner)
                        AND NOT has_function_privilege(@app,p.oid,'EXECUTE')
                        AND NOT EXISTS (SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a
                            WHERE a.privilege_type='EXECUTE' AND a.grantee NOT IN (p.proowner,r.oid))))
                    AND (NOT @require_grants OR has_function_privilege(r.oid,p.oid,'EXECUTE')))
                  FROM pg_proc p WHERE p.oid IN (SELECT oid FROM allowed WHERE oid IS NOT NULL))
                AND NOT has_schema_privilege(r.oid,'platform','USAGE WITH GRANT OPTION')
                AND (NOT @require_grants OR has_schema_privilege(r.oid,'platform','USAGE'))
            )
            """, connection, transaction);
        var authorityBoundary = ReferenceEquals(functions,IssuerObservationFunctions) || ReferenceEquals(functions,ChallengeAuthorityFunctions) || ReferenceEquals(functions, IssuerClaimantFunctions) || ReferenceEquals(functions, IssuerAuthorityReaderFunctions) || ReferenceEquals(functions,PreparationRetirementFunctions);
        command.Parameters.AddWithValue("hardened", authorityBoundary ? functions : ReferenceEquals(functions,IssuerExecutorFunctions) ? BoundIssuerWrites : Array.Empty<string>());
        command.Parameters.AddWithValue("worker", workerRole);
        command.Parameters.AddWithValue("app", applicationRole);
        command.Parameters.AddWithValue("require_grants", requireGrants);
        command.Parameters.AddWithValue("self", self);
        command.Parameters.AddWithValue("runtime", ReferenceEquals(functions, RuntimeFunctions) || ReferenceEquals(functions, GateFunctions) || ReferenceEquals(functions, DisableFunctions) || ReferenceEquals(functions, IssuerFunctions) || authorityBoundary || ReferenceEquals(functions,IssuerExecutorFunctions));
        command.Parameters.AddWithValue("functions", functions);
        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
            throw new InvalidOperationException("INSTALL_WORKER_ROLE_UNSAFE");
    }

    public static async Task ApplyAsync(NpgsqlConnection connection, string applicationRole, CancellationToken cancellationToken)
    {
        await ValidateAsync(connection, applicationRole, cancellationToken, requireContactSchema: true);
        var role = new NpgsqlCommandBuilder().QuoteIdentifier(applicationRole);
        await using var command = new NpgsqlCommand($"""
            GRANT EXECUTE ON FUNCTION platform.installation_disable_pending(uuid,uuid), platform.request_installation_uninstall(uuid,uuid,text,text,bigint,uuid), platform.begin_installation_disable(uuid,uuid,text,text,bigint,uuid), platform.uninstall_pending_installation(uuid,uuid,text,text,bigint,uuid), platform.accept_installation(uuid,text,text,uuid,text,uuid), platform.get_installation_manifest_summary(uuid,uuid), platform.get_installation_schema_summary(uuid,uuid), platform.get_installation_granted_scopes(uuid,uuid), platform.request_installation_consent(uuid,text,text,bigint,text,text[],uuid), platform.get_installation_consent_request(uuid,text,text), platform.request_installation_approval(uuid,text,text,bigint,text,text[],text[],text[],uuid), platform.get_installation_approval_request(uuid,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.register_manifest(bytea,text,bigint,text[],text[],text[],bytea[],text,text,text[],bytea[]) TO {role};
            GRANT USAGE ON SCHEMA platform, crm, outbox TO {role};
            GRANT SELECT, INSERT, UPDATE ON crm.contacts TO {role};
            GRANT EXECUTE ON FUNCTION platform.create_crm_definition(uuid,text,text,text,text,text[],text,text,boolean) TO {role};
            GRANT EXECUTE ON FUNCTION platform.mutate_contact_attribute(uuid,uuid,uuid,text,text,bigint,text,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.create_contact_note(uuid,uuid,text,text,bigint,text,text[]) TO {role};
            GRANT SELECT ON crm.tags, crm.contact_tags, crm.custom_field_defs, crm.contact_field_values, crm.timeline_entries TO {role};
            GRANT INSERT ON outbox.events TO {role};
            GRANT EXECUTE ON FUNCTION platform.append_contact_audit(uuid,uuid,text,text,text,text) TO {role};
            GRANT SELECT ON TABLE platform."__EFMigrationsHistory", platform.memberships, platform.installations TO {role};
            GRANT EXECUTE ON FUNCTION platform.list_principal_tenants(text,text,uuid,integer), platform.lock_active_membership(text,text,uuid), platform.create_tenant_with_owner(uuid,text,text,text,text), platform.update_membership(uuid,uuid,bigint,text,text,text,text,text), platform.lock_verified_staff(text,text), platform.invite_tenant_for_hash(bytea), platform.create_invite(uuid,text,text,text,bytea,text,text,text), platform.list_audit_entries(uuid,text,text,timestamptz,uuid,integer), platform.list_invites(uuid,text,text,uuid,integer), platform.revoke_invite(uuid,text,text,text,uuid), platform.accept_invite(bytea,text,text,text,text) TO {role};
            """, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task ValidateAsync(NpgsqlConnection connection, string applicationRole, CancellationToken cancellationToken, bool requireContactSchema = false)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
              SELECT FROM pg_roles WHERE rolname = @role AND rolname <> current_user
                AND rolcanlogin AND NOT rolsuper AND NOT rolbypassrls
                AND NOT EXISTS (SELECT FROM pg_roles privileged WHERE (privileged.rolsuper OR privileged.rolbypassrls) AND pg_has_role(@role, privileged.oid, 'MEMBER'))
            ) AND (
              SELECT (count(*)=2 OR (count(*)=0 AND NOT @require_contact_schema))
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
              WHERE (n.nspname='crm' AND c.relname='contacts') OR (n.nspname='outbox' AND c.relname='events')
            ) AND (
              SELECT (count(*)=2 OR (count(*)=0 AND NOT @require_contact_schema))
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname='crm' AND c.relname IN ('tags','contact_tags')
            ) AND (
              SELECT (count(*)=2 OR (count(*)=0 AND NOT @require_contact_schema))
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname='crm' AND c.relname IN ('custom_field_defs','contact_field_values')
            ) AND (
              SELECT (count(*)=1 OR NOT @require_contact_schema)
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.oid=to_regclass('crm.timeline_entries')
            ) AND (
              SELECT (count(*)=2 OR (count(*)=0 AND NOT @require_contact_schema))
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname='platform' AND c.relname IN ('installations','installation_work')
            ) AND (
              (NOT @require_contact_schema AND to_regclass('platform.integration_receiver_client_owners') IS NULL AND to_regprocedure('platform.bind_integration_receiver_clients(bytea)') IS NULL) OR
              (EXISTS (SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.integration_receiver_client_owners') AND c.relrowsecurity AND c.relforcerowsecurity)
                AND EXISTS (SELECT FROM pg_trigger t WHERE t.tgrelid=to_regclass('platform.integration_receiver_trust_history') AND t.tgname='integration_receiver_client_ownership_guard'
                  AND t.tgenabled='A' AND NOT t.tgisinternal AND t.tgfoid=to_regprocedure('platform.guard_integration_receiver_client_ownership()'))
                AND (SELECT count(*)=2 AND bool_and(p.oid IN (to_regprocedure('platform.bind_integration_receiver_clients(bytea)'),to_regprocedure('platform.guard_integration_receiver_client_ownership()'))
                  AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
                  FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname IN ('bind_integration_receiver_clients','guard_integration_receiver_client_ownership')))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.lock_integration_receiver_trust()') IS NULL AND to_regprocedure('platform.replace_integration_receiver_trust(bytea,bigint,uuid)') IS NULL) OR
              (to_regclass('platform.integration_receiver_trust_head') IS NOT NULL AND to_regclass('platform.integration_receiver_trust_history') IS NOT NULL
                AND (SELECT count(*)=2 AND bool_and(p.oid IN (to_regprocedure('platform.lock_integration_receiver_trust()'),to_regprocedure('platform.replace_integration_receiver_trust(bytea,bigint,uuid)'))
                  AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
                FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname IN ('lock_integration_receiver_trust','replace_integration_receiver_trust')))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.reserve_integration_authorization_check_v3(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,timestamptz,timestamptz,uuid)') IS NULL) OR
              (SELECT count(*)=1 AND bool_and(p.oid=to_regprocedure('platform.reserve_integration_authorization_check_v3(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,timestamptz,timestamptz,uuid)')
                AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
               FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname='reserve_integration_authorization_check_v3')
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.reserve_integration_authorization_check_v2(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,timestamptz,uuid)') IS NULL) OR
              (SELECT count(*)=1 AND bool_and(p.oid=to_regprocedure('platform.reserve_integration_authorization_check_v2(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,timestamptz,uuid)')
                AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
               FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname='reserve_integration_authorization_check_v2')
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.reserve_integration_authorization_check(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,uuid)') IS NULL) OR
              (EXISTS (SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.integration_authorization_checks') AND c.relrowsecurity AND c.relforcerowsecurity)
                AND to_regclass('platform.integration_authorization_clock') IS NOT NULL
                AND (SELECT count(*)=1 AND bool_and(p.oid=to_regprocedure('platform.reserve_integration_authorization_check(uuid,uuid,uuid,uuid,uuid,uuid,text,bytea,bytea,timestamptz,uuid)')
                  AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
                 FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname='reserve_integration_authorization_check'))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.guard_installation_health_evidence(uuid,uuid,uuid,bigint,text,text,uuid,uuid,bytea)') IS NULL) OR
              (SELECT count(*)=1 AND bool_and(p.oid=to_regprocedure('platform.guard_installation_health_evidence(uuid,uuid,uuid,bigint,text,text,uuid,uuid,bytea)')
                AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
               FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname='guard_installation_health_evidence')
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.confirm_installation_credential_delivery(uuid,uuid,uuid,bigint,text,text,uuid,uuid,bigint,text,uuid)') IS NULL) OR
              (EXISTS (SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_credential_deliveries') AND c.relrowsecurity AND c.relforcerowsecurity)
               AND (SELECT count(*)=1 AND bool_and(p.oid=to_regprocedure('platform.confirm_installation_credential_delivery(uuid,uuid,uuid,bigint,text,text,uuid,uuid,bigint,text,uuid)')
                 AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
                FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname='confirm_installation_credential_delivery'))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.issue_installation_activation_permit(uuid,uuid,uuid,bigint,text,text,text,text,bytea,text,bigint,bigint,uuid,uuid,bytea)') IS NULL
                AND to_regprocedure('platform.consume_installation_activation_permit(uuid,uuid,uuid,uuid,bigint,text,text,text,bytea,uuid,bytea)') IS NULL) OR
              (EXISTS (SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_activation_permits') AND c.relrowsecurity AND c.relforcerowsecurity)
               AND (SELECT count(*)=2 AND bool_and(p.oid IN (to_regprocedure('platform.issue_installation_activation_permit(uuid,uuid,uuid,bigint,text,text,text,text,bytea,text,bigint,bigint,uuid,uuid,bytea)'),
                 to_regprocedure('platform.consume_installation_activation_permit(uuid,uuid,uuid,uuid,bigint,text,text,text,bytea,uuid,bytea)')) AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE
                 AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
                FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname IN ('issue_installation_activation_permit','consume_installation_activation_permit')))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.begin_installation_vault_retirement(uuid,uuid,uuid,text,text)') IS NULL AND to_regprocedure('platform.finish_installation_vault_retirement(uuid,uuid,uuid,text,text)') IS NULL) OR
              (SELECT count(*)=2 AND bool_and(p.oid IN (to_regprocedure('platform.begin_installation_vault_retirement(uuid,uuid,uuid,text,text)'),
                  to_regprocedure('platform.finish_installation_vault_retirement(uuid,uuid,uuid,text,text)'))
                AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE
                AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
               FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname IN ('begin_installation_vault_retirement','finish_installation_vault_retirement'))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.uninstall_pending_installation(uuid,uuid,text,text,bigint,uuid)') IS NULL) OR
              (SELECT count(*)=1 AND bool_and(p.oid=to_regprocedure('platform.uninstall_pending_installation(uuid,uuid,text,text,bigint,uuid)')
                AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE
                AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE WITH GRANT OPTION'))
               FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname='uninstall_pending_installation')
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.create_installation_credential_intent(uuid,uuid,uuid,bigint,text,text,uuid,uuid,text,uuid)') IS NULL) OR
              (EXISTS (SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_credential_intents') AND c.relrowsecurity AND c.relforcerowsecurity)
               AND (SELECT count(*)=3 AND bool_and(p.oid IN (
                    to_regprocedure('platform.create_installation_credential_intent(uuid,uuid,uuid,bigint,text,text,uuid,uuid,text,uuid)'),
                    to_regprocedure('platform.begin_installation_credential_write(uuid,uuid,bigint)'),
                    to_regprocedure('platform.finish_installation_credential_write(uuid,uuid,bigint,bigint)'))
                  AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE
                  AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
                 FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname IN
                   ('create_installation_credential_intent','begin_installation_credential_write','finish_installation_credential_write')))
            ) AND (
              (to_regprocedure('platform.list_issuer_preparation_tenants(uuid,integer)') IS NULL OR
               (SELECT count(*)=4 AND bool_and(p.oid IN (to_regprocedure('platform.list_issuer_preparation_tenants(uuid,integer)'),to_regprocedure('platform.claim_issuer_preparation(uuid)'),
                    to_regprocedure('platform.finish_issuer_preparation(uuid,uuid,uuid,bigint,text,text,text[])'),to_regprocedure('platform.release_issuer_preparation(uuid,uuid,bigint)'))
                  AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
                FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname IN ('list_issuer_preparation_tenants','claim_issuer_preparation','finish_issuer_preparation','release_issuer_preparation'))) AND (
              (to_regprocedure('platform.issuer_lock_installation_trust()') IS NULL OR
               (SELECT count(*)=1 AND bool_and(p.oid=to_regprocedure('platform.issuer_lock_installation_trust()') AND p.prosecdef AND
                   ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
                FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname='issuer_lock_installation_trust')) AND (
              (to_regclass('platform.installation_issuer_provision_intents') IS NULL AND
               to_regprocedure('platform.get_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,text)') IS NULL AND
               to_regprocedure('platform.create_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,uuid,text,text,text,text,text,text[],uuid)') IS NULL AND
               to_regprocedure('platform.advance_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,uuid,text,text,text)') IS NULL) OR
              (EXISTS (SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_issuer_provision_intents') AND c.relrowsecurity AND c.relforcerowsecurity)
               AND (SELECT count(*)=3 AND bool_and(p.oid IN (
                    to_regprocedure('platform.get_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,text)'),
                    to_regprocedure('platform.create_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,uuid,text,text,text,text,text,text[],uuid)'),
                    to_regprocedure('platform.advance_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,uuid,text,text,text)'))
                  AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE
                  AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
                 FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname IN
                   ('get_installation_issuer_provision_intent','create_installation_issuer_provision_intent','advance_installation_issuer_provision_intent')))))
            ) AND (
              (to_regprocedure('platform.get_disable_issuer_secret(uuid,uuid,bigint)') IS NULL AND to_regprocedure('platform.advance_disable_issuer_secret(uuid,uuid,bigint,uuid,text,text)') IS NULL) OR
              (SELECT count(*)=2 AND bool_and(p.oid IN (to_regprocedure('platform.get_disable_issuer_secret(uuid,uuid,bigint)'),
                    to_regprocedure('platform.advance_disable_issuer_secret(uuid,uuid,bigint,uuid,text,text)'))
                  AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE
                  AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
                 FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname IN ('get_disable_issuer_secret','advance_disable_issuer_secret'))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.get_installation_credential_intent(uuid,uuid,uuid,bigint,text,text)') IS NULL) OR
              (SELECT count(*)=1 AND bool_and(p.oid=to_regprocedure('platform.get_installation_credential_intent(uuid,uuid,uuid,bigint,text,text)')
                AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE
                AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
               FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname='get_installation_credential_intent')
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.request_installation_approval(uuid,text,text,bigint,text,text[],text[],text[],uuid)') IS NULL) OR
              (EXISTS (SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_approval_requests') AND c.relrowsecurity AND c.relforcerowsecurity)
               AND (SELECT count(*)=4 AND bool_and(p.oid IN (
                    to_regprocedure('platform.request_installation_approval(uuid,text,text,bigint,text,text[],text[],text[],uuid)'),
                    to_regprocedure('platform.get_installation_approval_request(uuid,text,text)'),
                    to_regprocedure('platform.peek_installation_approval_request(uuid)'),
                    to_regprocedure('platform.finish_installation_approval_request(uuid,uuid,text)'))
                  AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT has_function_privilege('public',p.oid,'EXECUTE')
                  AND NOT has_function_privilege(@role,p.oid,'EXECUTE WITH GRANT OPTION')
                  AND (p.proname NOT IN ('peek_installation_approval_request','finish_installation_approval_request') OR NOT has_function_privilege(@role,p.oid,'EXECUTE')))
                 FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname IN
                   ('request_installation_approval','get_installation_approval_request','peek_installation_approval_request','finish_installation_approval_request')))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.get_installation_consent_request(uuid,text,text)') IS NULL) OR
              ((SELECT count(*)=1 AND bool_and(p.oid=to_regprocedure('platform.get_installation_consent_request(uuid,text,text)')
                  AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT has_function_privilege('public',p.oid,'EXECUTE')
                  AND NOT has_function_privilege(@role,p.oid,'EXECUTE WITH GRANT OPTION'))
                FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname='get_installation_consent_request')
                AND (SELECT count(*)=2 AND bool_and(p.oid IN (to_regprocedure('platform.peek_installation_consent_request(uuid)'),to_regprocedure('platform.finish_installation_consent_request(uuid,uuid,text)'))
                  AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE
                  AND NOT has_function_privilege('public',p.oid,'EXECUTE') AND NOT has_function_privilege(@role,p.oid,'EXECUTE'))
                FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname IN ('peek_installation_consent_request','finish_installation_consent_request')))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.request_installation_consent(uuid,text,text,bigint,text,text[],uuid)') IS NULL) OR
              (EXISTS (SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_consent_requests') AND c.relrowsecurity AND c.relforcerowsecurity)
                AND (SELECT count(*)=1 AND bool_and(p.oid=to_regprocedure('platform.request_installation_consent(uuid,text,text,bigint,text,text[],uuid)')
                  AND p.prosecdef AND ('search_path=pg_catalog'=ANY(p.proconfig)) IS TRUE AND NOT has_function_privilege('public',p.oid,'EXECUTE')
                  AND NOT has_function_privilege(@role,p.oid,'EXECUTE WITH GRANT OPTION'))
                  FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform') AND p.proname='request_installation_consent'))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.store_installation_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[])') IS NULL) OR
              (to_regprocedure('platform.store_installation_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[])') IS NOT NULL AND EXISTS (
                SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_manifest_snapshots')
                  AND c.relrowsecurity AND c.relforcerowsecurity))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.issue_installation_bootstrap_permit(uuid,uuid,bigint,text,text,uuid)') IS NULL) OR
              (to_regprocedure('platform.issue_installation_bootstrap_permit(uuid,uuid,bigint,text,text,uuid)') IS NOT NULL AND EXISTS (
                SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_bootstrap_permits')
                  AND c.relrowsecurity AND c.relforcerowsecurity))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.issue_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea)') IS NULL) OR
              (to_regprocedure('platform.issue_installation_challenge(uuid,uuid,uuid,bigint,text,text,bigint,bigint,uuid,uuid,bytea)') IS NOT NULL AND EXISTS (
                SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_challenges') AND c.relrowsecurity AND c.relforcerowsecurity))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.store_installation_approval(uuid,uuid,text,text,bigint,text,text[],text[],text[],uuid,bigint)') IS NULL) OR
              (to_regprocedure('platform.store_installation_approval(uuid,uuid,text,text,bigint,text,text[],text[],text[],uuid,bigint)') IS NOT NULL AND EXISTS (
                SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_approvals') AND c.relrowsecurity AND c.relforcerowsecurity))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.store_installation_schemas(uuid,uuid,bigint,text,bigint,text[],text[],text[],bytea[])') IS NULL) OR
              (to_regprocedure('platform.store_installation_schemas(uuid,uuid,bigint,text,bigint,text[],text[],text[],bytea[])') IS NOT NULL AND EXISTS (
                SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_schema_snapshots')
                  AND c.relrowsecurity AND c.relforcerowsecurity))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.issue_installation_schema_permit(uuid,uuid,bigint,text,bytea,text,bigint,uuid,bytea)') IS NULL) OR
              (to_regprocedure('platform.issue_installation_schema_permit(uuid,uuid,bigint,text,bytea,text,bigint,uuid,bytea)') IS NOT NULL AND EXISTS (
                SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_schema_permits')
                  AND c.relrowsecurity AND c.relforcerowsecurity))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.store_installation_egress_consent(uuid,uuid,text,text,bigint,text,text[],uuid)') IS NULL) OR
              (to_regprocedure('platform.store_installation_egress_consent(uuid,uuid,text,text,bigint,text,text[],uuid)') IS NOT NULL AND EXISTS (
                SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_egress_consents')
                  AND c.relrowsecurity AND c.relforcerowsecurity))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.claim_installation_disable(uuid,uuid,bigint)') IS NULL) OR
              (to_regprocedure('platform.claim_installation_disable(uuid,uuid,bigint)') IS NOT NULL
               AND to_regprocedure('platform.lock_installation_disable_lease(uuid,uuid,bigint)') IS NOT NULL
               AND to_regprocedure('platform.record_installation_vault_binding_verified(uuid,uuid,bigint,uuid,uuid,text)') IS NOT NULL
               AND to_regprocedure('platform.mark_installation_issuer_revoked(uuid,uuid,bigint,uuid)') IS NOT NULL
               AND to_regprocedure('platform.begin_installation_vault_disable(uuid,uuid,bigint,uuid,uuid)') IS NOT NULL
               AND to_regprocedure('platform.mark_installation_vault_retired(uuid,uuid,bigint,uuid,uuid)') IS NOT NULL
               AND to_regprocedure('platform.finish_installation_disable(uuid,uuid,bigint)') IS NOT NULL)
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.register_installation_issuer_binding(uuid,uuid,uuid,uuid,bigint,text,text,text,text,text,uuid,uuid)') IS NULL) OR
              (to_regprocedure('platform.register_installation_issuer_binding(uuid,uuid,uuid,uuid,bigint,text,text,text,text,text,uuid,uuid)') IS NOT NULL AND EXISTS (
                SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_issuer_bindings') AND c.relrowsecurity AND c.relforcerowsecurity)
               AND EXISTS (SELECT FROM pg_trigger t WHERE t.tgrelid=to_regclass('platform.installation_issuer_bindings') AND t.tgname='prevent_installation_issuer_binding_mutation'
                 AND NOT t.tgisinternal AND t.tgenabled='A' AND t.tgfoid=to_regprocedure('platform.prevent_installation_issuer_binding_mutation()'))
               AND ((NOT @require_contact_schema AND NOT EXISTS (SELECT FROM pg_attribute a WHERE a.attrelid=to_regclass('platform.installation_issuer_bindings') AND a.attname='primary_binding' AND NOT a.attisdropped)) OR
                 EXISTS (SELECT FROM pg_index i JOIN pg_attribute a ON a.attrelid=i.indrelid AND a.attname='primary_binding' AND a.attnotnull AND NOT a.attisdropped
                   WHERE i.indrelid=to_regclass('platform.installation_issuer_bindings') AND i.indexrelid=to_regclass('platform.installation_issuer_primary')
                     AND i.indisunique AND i.indisvalid AND pg_get_expr(i.indpred,i.indrelid)='primary_binding'
                     AND pg_get_indexdef(i.indexrelid) LIKE '%(tenant_id, installation_id, generation_id) WHERE primary_binding')))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.begin_installation_disable(uuid,uuid,text,text,bigint,uuid)') IS NULL) OR
              (to_regprocedure('platform.begin_installation_disable(uuid,uuid,text,text,bigint,uuid)') IS NOT NULL AND EXISTS (
                SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_disable_intents') AND c.relrowsecurity AND c.relforcerowsecurity)
               AND EXISTS (SELECT FROM pg_trigger t WHERE t.tgrelid=to_regclass('platform.installations') AND t.tgname='fence_installation_disable_pending'
                 AND NOT t.tgisinternal AND t.tgenabled='A' AND t.tgfoid=to_regprocedure('platform.fence_installation_disable_pending()')))
            ) AND (
              (NOT @require_contact_schema AND to_regprocedure('platform.request_installation_uninstall(uuid,uuid,text,text,bigint,uuid)') IS NULL) OR
              (to_regprocedure('platform.request_installation_uninstall(uuid,uuid,text,text,bigint,uuid)') IS NOT NULL AND EXISTS (
                SELECT FROM pg_class c WHERE c.oid=to_regclass('platform.installation_uninstall_requests') AND c.relrowsecurity AND c.relforcerowsecurity))
            ) AND (
              NOT @require_contact_schema OR (to_regprocedure('platform.installation_disable_pending(uuid,uuid)') IS NOT NULL
                AND to_regprocedure('platform.get_installation_manifest_summary(uuid,uuid)') IS NOT NULL
                AND to_regprocedure('platform.get_installation_schema_summary(uuid,uuid)') IS NOT NULL
                AND to_regprocedure('platform.get_installation_granted_scopes(uuid,uuid)') IS NOT NULL)
            ) AND (
              to_regclass('platform.installations') IS NULL OR
              (to_regprocedure('platform.accept_installation(uuid,text,text,uuid,text,uuid)') IS NOT NULL
               AND to_regprocedure('platform.audit_installation_acceptance()') IS NOT NULL
               AND EXISTS (SELECT FROM pg_trigger t WHERE t.tgrelid=to_regclass('platform.installations')
                   AND t.tgname='audit_installation_acceptance' AND NOT t.tgisinternal
                   AND t.tgenabled IN ('O','A') AND t.tgtype=5
                   AND t.tgfoid=to_regprocedure('platform.audit_installation_acceptance()')))
            ) AND (
              -- Evaluate the login and every role it can assume, including non-inherited grants.
              SELECT bool_and(
                  NOT has_database_privilege(rolname, current_database(), 'CREATE')
                  AND NOT has_schema_privilege(rolname, 'public', 'CREATE')
                  AND NOT EXISTS (
                    SELECT FROM pg_namespace n WHERE n.nspname IN ('platform','audit','crm','outbox')
                    AND (has_schema_privilege(rolname, n.oid, 'CREATE') OR pg_has_role(rolname, n.nspowner, 'MEMBER'))
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname IN ('platform','audit','crm','outbox') AND pg_has_role(rolname, c.relowner, 'MEMBER')
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname IN ('platform','audit','crm','outbox') AND pg_has_role(rolname, p.proowner, 'MEMBER')
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname='platform' AND p.proname IN ('installation_disable_pending','request_installation_uninstall','list_installation_disable_tenants','peek_installation_disable','record_installation_vault_binding_verified','claim_installation_disable','lock_installation_disable_lease','mark_installation_issuer_revoked','begin_installation_vault_disable','mark_installation_vault_retired','finish_installation_disable','prevent_installation_issuer_binding_mutation','register_installation_issuer_binding','fence_installation_disable_pending','begin_installation_disable','bind_installation_approval','bind_installation_egress_consent','get_installation_challenge','issue_installation_challenge','consume_installation_challenge','heartbeat_installation_activation_work','claim_installation_activation_work','gate_sensitive_logging_safe','gate_lock_installation_trust','get_installation_action_actor','get_installation_action_approval','lock_installation_action_proof','get_installation_activation_approval','lock_installation_activation_proof','store_installation_approval','lock_installation_approval_proof','get_installation_schema_correlation','store_installation_schemas','consume_installation_schema_permit','issue_installation_schema_permit','expire_installation_schema_work','fail_installation_schema_work','heartbeat_installation_schema_work','claim_installation_schema_work','get_installation_schema_candidate','get_installation_work_source','get_installation_granted_scopes','get_installation_schema_summary','get_installation_manifest_summary','lock_installation_actor','store_installation_signed_manifest','store_installation_manifest','lock_installation_trust','replace_installation_trust','claim_installation_work','heartbeat_installation_work','fail_installation_work','expire_installation_work','list_installation_work_tenants','audit_installation_acceptance','accept_installation','register_manifest','create_tenant_with_owner','update_membership','lock_verified_staff','audit_staff_binding_change','invite_tenant_for_hash','create_invite','list_invites','list_audit_entries','revoke_invite','require_invite_manager','accept_invite','append_contact_audit','create_crm_definition','create_contact_note','mutate_contact_attribute','set_contact_tag','set_contact_field')
                    AND (has_function_privilege('public', p.oid, 'EXECUTE') OR NOT p.prosecdef OR ('search_path=pg_catalog' = ANY(p.proconfig)) IS DISTINCT FROM true)
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform')
                      AND p.proname IN ('list_installation_disable_tenants','peek_installation_disable','record_installation_vault_binding_verified','claim_installation_disable','lock_installation_disable_lease','mark_installation_issuer_revoked','begin_installation_vault_disable','mark_installation_vault_retired','finish_installation_disable','prevent_installation_issuer_binding_mutation','register_installation_issuer_binding','fence_installation_disable_pending','bind_installation_approval','bind_installation_egress_consent','get_installation_challenge','issue_installation_challenge','consume_installation_challenge','heartbeat_installation_activation_work','claim_installation_activation_work','gate_sensitive_logging_safe','gate_lock_installation_trust','get_installation_action_actor','get_installation_action_approval','lock_installation_action_proof','get_installation_activation_approval','lock_installation_activation_proof','store_installation_approval','lock_installation_approval_proof','get_installation_schema_correlation','store_installation_schemas','consume_installation_schema_permit','issue_installation_schema_permit','expire_installation_schema_work','fail_installation_schema_work','heartbeat_installation_schema_work','claim_installation_schema_work','get_installation_schema_candidate','get_installation_work_source','bootstrap_sensitive_logging_safe','issue_installation_bootstrap_capability','consume_installation_bootstrap_capability','consume_installation_bootstrap_with_policy','replace_installation_egress_policy_with_networks','consume_installation_bootstrap_with_lifetime','consume_installation_bootstrap_permit','replace_installation_egress_policy','issue_installation_bootstrap_permit','lock_installation_consent_actors','lock_installation_consent_proof','store_reverified_installation_consent','store_installation_egress_consent','lock_installation_actor','store_installation_signed_manifest','store_installation_manifest','lock_installation_trust','replace_installation_trust','claim_installation_work','heartbeat_installation_work','fail_installation_work','expire_installation_work','list_installation_work_tenants') AND has_function_privilege(rolname,p.oid,'EXECUTE')
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform')
                      AND (@require_contact_schema OR to_regprocedure('platform.mutate_contact_attribute(uuid,uuid,uuid,text,text,bigint,text,text,text)') IS NOT NULL)
                      AND p.proname IN ('set_contact_tag','set_contact_field') AND has_function_privilege(rolname,p.oid,'EXECUTE')
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE (n.nspname='crm' AND c.relname='contacts' AND has_table_privilege(rolname,c.oid,'DELETE,TRUNCATE,REFERENCES,TRIGGER'))
                       OR (n.nspname='crm' AND c.relname IN ('tags','contact_tags','custom_field_defs','contact_field_values','timeline_entries') AND (has_table_privilege(rolname,c.oid,'INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER') OR has_any_column_privilege(rolname,c.oid,'INSERT,UPDATE,REFERENCES')))
                       OR (n.nspname='outbox' AND c.relname='events' AND (has_table_privilege(rolname,c.oid,'SELECT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER') OR has_any_column_privilege(rolname,c.oid,'SELECT,UPDATE,REFERENCES')))
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname='platform' AND c.relname IN ('installation_trust_head','installation_trust_history','installation_manifest_snapshots','installation_egress_consents','installation_egress_policy_head','installation_egress_policy_history','installation_bootstrap_permits','installation_schema_permits','installation_schema_snapshots','installation_approvals','installation_challenges','installation_consent_requests','installation_approval_requests','installation_credential_intents','installation_activation_permits','installation_credential_deliveries','installation_disable_intents','installation_uninstall_requests','installation_issuer_bindings','installation_issuer_provision_intents','integration_authorization_checks','integration_authorization_clock','integration_receiver_trust_head','integration_receiver_trust_history','integration_receiver_client_owners')
                    AND (has_table_privilege(rolname,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                      OR has_any_column_privilege(rolname,c.oid,'SELECT,INSERT,UPDATE,REFERENCES'))
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname='platform' AND c.relname IN ('installations','installation_work')
                    AND (has_table_privilege(rolname, c.oid, 'INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                      OR has_any_column_privilege(rolname, c.oid, 'INSERT,UPDATE,REFERENCES')
                      OR (c.relname='installation_work' AND (has_table_privilege(rolname, c.oid, 'SELECT') OR has_any_column_privilege(rolname, c.oid, 'SELECT'))))
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname='platform' AND c.relname='memberships'
                    AND (has_table_privilege(rolname, c.oid, 'INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                      OR has_any_column_privilege(rolname, c.oid, 'INSERT,UPDATE,REFERENCES'))
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname='audit' AND c.relname IN ('entries','staff_binding_changes')
                    AND (has_table_privilege(rolname, c.oid, 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER') OR has_any_column_privilege(rolname, c.oid, 'SELECT,INSERT,UPDATE,REFERENCES'))
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname='platform' AND c.relname IN ('tenants','staff_bindings','invites','manifest_candidates','manifest_schemas')
                    AND (has_table_privilege(rolname, c.oid, 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                      OR has_any_column_privilege(rolname, c.oid, 'SELECT,INSERT,UPDATE,REFERENCES'))
                  )
              )
              FROM pg_roles WHERE pg_has_role(@role, oid, 'SET')
            )
            """, connection);
        command.Parameters.AddWithValue("role", applicationRole);
        command.Parameters.AddWithValue("require_contact_schema", requireContactSchema);
        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
            throw new InvalidOperationException("Application role boundary invalid.");
    }
}
