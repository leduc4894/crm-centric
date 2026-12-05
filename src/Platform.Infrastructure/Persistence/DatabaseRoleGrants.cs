using Npgsql;

namespace Platform.Infrastructure.Persistence;

public static class DatabaseRoleGrants
{
    public static async Task ApplyAsync(NpgsqlConnection connection, string applicationRole, CancellationToken cancellationToken)
    {
        await ValidateAsync(connection, applicationRole, cancellationToken, requireContactSchema: true);
        var role = new NpgsqlCommandBuilder().QuoteIdentifier(applicationRole);
        await using var command = new NpgsqlCommand($"""
            GRANT EXECUTE ON FUNCTION platform.installation_approval_status(uuid,uuid,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.installation_details(uuid,uuid,uuid,integer,text,text), platform.installation_precondition(uuid,uuid,text,text), platform.uninstall_with_revision(uuid,uuid,bigint,text,text,text), platform.disable_installation(uuid,uuid,bigint,text,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.admit_installation(uuid,uuid,text,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.proof_key_flow(uuid,uuid,uuid,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.requires_installation_proof(uuid,uuid,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.can_stage_manifest(uuid,uuid,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.stage_verified_release(uuid,uuid,bytea,jsonb,text,text,bytea,text,bytea,text,text,uuid) TO {role};
            GRANT EXECUTE ON FUNCTION platform.catalog_descriptors(uuid,uuid,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.approve_snapshot(uuid,uuid,bytea,bigint,text[],text,text,uuid) TO {role};
            GRANT EXECUTE ON FUNCTION platform.quarantine_lost_predecessor(uuid,uuid,uuid,text,text,uuid,uuid) TO {role};
            GRANT EXECUTE ON FUNCTION platform.rotation_intent(uuid,uuid,text,uuid,bytea,text,text,uuid,uuid), platform.manage_secret(uuid,uuid,uuid,text,text,boolean,uuid), platform.eligible_secret(uuid,uuid,uuid,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.secret_intent(uuid,uuid,text,uuid,bytea,text,text,uuid), platform.claim_secret_intent(uuid,uuid,uuid,text,text,uuid), platform.finish_secret_intent(uuid,uuid,uuid,text,text,uuid,text,uuid) TO {role};
            GRANT EXECUTE ON FUNCTION platform.create_secret_binding(uuid,uuid,text,text,text,text,uuid), platform.read_secret_binding(uuid,uuid,uuid,text,text), platform.inbound_binding(uuid,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.reserve_direct_credential(uuid,uuid,text,uuid,bytea,bigint,text,text,text), platform.poll_direct_credential(uuid,uuid,uuid,text,text), platform.poll_direct_credential_details(uuid,uuid,uuid,text,text), platform.list_direct_credentials(uuid,uuid,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.read_direct_credential_test(uuid,uuid,text,bigint,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.lookup_direct_inbound_binding(uuid,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.read_direct_inbox_dedup_authority() TO {role};
            GRANT EXECUTE ON FUNCTION platform.admit_direct_credential_test(uuid,uuid,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.revoke_direct_credential(uuid,uuid,text,uuid,bigint,text,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.create_direct_connection(uuid,text,text,text,text,text), platform.read_direct_connection(uuid,uuid,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.begin_direct_attachment(uuid,uuid,text,text), platform.finish_direct_attachment(uuid,uuid,uuid,bigint,text,text,text,uuid,bytea,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.reconcile_direct_action(uuid,uuid,bigint,uuid,text,text,text,text,uuid) TO {role};
            GRANT EXECUTE ON FUNCTION platform.read_direct_action_status(uuid,uuid,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.list_direct_actions(uuid,uuid,integer,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.list_direct_event_reviews(uuid,uuid,integer,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.list_direct_connections(uuid,uuid,integer,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.put_direct_action_catalog(uuid,uuid,bigint,integer,text,text,text,jsonb,jsonb,text,text,text), platform.read_direct_action_catalog(uuid,uuid,integer,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.put_direct_action_catalog_v2(uuid,uuid,bigint,integer,text,text,text,jsonb,jsonb,text,text,integer,text,text,text), platform.read_direct_action_catalog_v2(uuid,uuid,integer,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.put_direct_action_catalog_v3(uuid,uuid,bigint,integer,text,text,text,jsonb,jsonb,text,text,integer,text,text,text), platform.read_direct_action_catalog_v3(uuid,uuid,integer,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.transition_direct_connection(uuid,uuid,bigint,text,text,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.read_direct_connection_retirement(uuid,uuid,text,text), platform.retire_direct_connection(uuid,uuid,bigint,text,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.put_direct_event_catalog(uuid,uuid,bigint,integer,text,text,text,jsonb,text,text,text), platform.read_direct_event_catalog(uuid,uuid,integer,text,text) TO {role};
            GRANT USAGE ON SCHEMA platform, crm, outbox TO {role};
            GRANT SELECT, INSERT, UPDATE ON crm.contacts TO {role};
            GRANT EXECUTE ON FUNCTION platform.create_crm_definition(uuid,text,text,text,text,text[],text,text,boolean) TO {role};
            GRANT EXECUTE ON FUNCTION platform.mutate_contact_attribute(uuid,uuid,uuid,text,text,bigint,text,text,text) TO {role};
            GRANT EXECUTE ON FUNCTION platform.create_contact_note(uuid,uuid,text,text,bigint,text,text[]) TO {role};
            GRANT SELECT ON crm.tags, crm.contact_tags, crm.custom_field_defs, crm.contact_field_values, crm.timeline_entries, crm.timeline_positions TO {role};
            GRANT INSERT ON outbox.events TO {role};
            GRANT EXECUTE ON FUNCTION platform.append_contact_audit(uuid,uuid,text,text,text,text) TO {role};
            GRANT SELECT ON TABLE platform."__EFMigrationsHistory", platform.memberships TO {role};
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
                AND NOT EXISTS (SELECT FROM pg_catalog.pg_auth_members m WHERE m.member=pg_roles.oid OR m.roleid=pg_roles.oid)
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
              SELECT (count(*)=2 OR NOT @require_contact_schema)
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.oid IN (to_regclass('crm.timeline_entries'),to_regclass('crm.timeline_positions'))
            ) AND (
              SELECT (count(*)=2 OR (count(*)=0 AND NOT @require_contact_schema))
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.relnamespace=to_regnamespace('integration')
                AND c.relname IN ('installations','credential_bindings')
            ) AND (
              SELECT (count(*)=2 OR (count(*)=0 AND NOT @require_contact_schema))
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname='integration' AND c.relname IN ('direct_credential_bindings','direct_credential_operations')
            ) AND (
              SELECT (count(*)=1 OR NOT @require_contact_schema)
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.oid=to_regclass('integration.direct_connections')
            ) AND (
              SELECT (count(*)=1 OR NOT @require_contact_schema)
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.oid=to_regclass('integration.direct_event_catalog')
            ) AND (
              SELECT (count(*)=2 OR (count(*)=0 AND NOT @require_contact_schema))
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.relnamespace=to_regnamespace('integration')
                AND c.relname IN ('direct_event_inbox','direct_event_work')
            ) AND (
              SELECT (count(*)=CASE WHEN to_regclass('integration.direct_action_reconciliation') IS NOT NULL THEN 6 WHEN to_regprocedure('integration.require_direct_action_worker(uuid)') IS NULL THEN 2 ELSE 5 END OR (count(*)=0 AND NOT @require_contact_schema))
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.relnamespace=to_regnamespace('integration')
                AND c.relname IN ('direct_action_outbox','direct_action_attempt','direct_action_worker_authority','direct_action_grants','direct_action_grant_audit','direct_action_reconciliation')
            ) AND (
              SELECT (count(*)=2 OR (count(*)=0 AND NOT @require_contact_schema))
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.relnamespace=to_regnamespace('integration')
                AND c.relname IN ('direct_event_projection_work','direct_projection_checkpoint')
            ) AND (
              SELECT (count(*)=1 OR NOT @require_contact_schema)
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.oid=to_regclass('integration.direct_inbox_rotation_audit')
            ) AND (
              SELECT (count(*)=2 OR (count(*)=0 AND NOT @require_contact_schema))
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.relnamespace=to_regnamespace('integration')
                AND c.relname IN ('direct_event_subscription_revision','direct_event_subscriptions')
            ) AND (
              SELECT (count(*)=1 OR NOT @require_contact_schema)
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.oid=to_regclass('integration.direct_action_catalog')
            ) AND (
              SELECT (count(*)=1 OR NOT @require_contact_schema) AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.oid=to_regclass('integration.credential_work_holds')
            ) AND (
              SELECT (count(*)=1 OR NOT @require_contact_schema)
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.oid=to_regclass('integration.manifest_snapshots')
            ) AND (
              SELECT (count(*)=1 OR NOT @require_contact_schema)
                AND coalesce(bool_and(c.relrowsecurity AND c.relforcerowsecurity),true)
              FROM pg_class c WHERE c.oid=to_regclass('integration.manifest_proofs')
            ) AND (
              -- Evaluate the login and every role it can assume, including non-inherited grants.
              SELECT bool_and(
                  NOT has_database_privilege(rolname, current_database(), 'CREATE')
                  AND (to_regrole('crm_direct_inbox_ingress') IS NULL OR NOT pg_has_role(rolname,to_regrole('crm_direct_inbox_ingress'),'MEMBER'))
                  AND (to_regrole('crm_direct_event_dispatch') IS NULL OR NOT pg_has_role(rolname,to_regrole('crm_direct_event_dispatch'),'MEMBER'))
                  AND NOT has_schema_privilege(rolname, 'public', 'CREATE')
                  AND NOT EXISTS (
                    SELECT FROM pg_namespace n WHERE n.nspname IN ('platform','audit','crm','outbox','integration')
                    AND (has_schema_privilege(rolname, n.oid, 'CREATE') OR pg_has_role(rolname, n.nspowner, 'MEMBER'))
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname IN ('platform','audit','crm','outbox','integration') AND pg_has_role(rolname, c.relowner, 'MEMBER')
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname IN ('platform','audit','crm','outbox','integration') AND pg_has_role(rolname, p.proowner, 'MEMBER')
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    WHERE n.nspname='platform' AND p.proname IN ('finish_direct_action_before_permit','retry_direct_action','read_direct_action_retry_context','recover_direct_action','complete_direct_action','read_direct_action_contract','read_direct_action_attempt_context','claim_direct_action','read_direct_action_lease','permit_direct_action','permit_direct_action_permanent_v1','unchecked_claim_direct_action','unchecked_read_direct_action_lease','unchecked_permit_direct_action','set_direct_action_grant','purge_direct_action_payload','enqueue_direct_action','consume_initial_challenge','initial_challenge_preparation','seal_initial_challenge','initial_challenge_result','restart_initial_challenge','reserve_initial_challenge','initial_challenge_evidence','finish_initial_challenge','reconcile_publisher_revocation','approval_evidence','commit_install_approval','confirm_pending_proof_key','operator_provision_intent','enroll_outbound_registration','outbound_proof_attempt','finish_outbound_proof','outbound_proof_result','record_outbound_token_expiry','operator_outbound_intent','attest_outbound_retirement','enroll_publisher','revoke_publisher','reserve_direct_credential','poll_direct_credential','poll_direct_credential_details','read_direct_credential_test','lookup_direct_inbound_binding','read_direct_inbox_dedup_authority','admit_direct_credential_test','list_direct_credentials','revoke_direct_credential','create_direct_connection','read_direct_connection','list_direct_connections','list_direct_event_reviews','list_direct_actions','read_direct_action_status','reconcile_direct_action','begin_direct_attachment','finish_direct_attachment','transition_direct_connection','read_direct_connection_retirement','retire_direct_connection','put_direct_action_catalog','read_direct_action_catalog','put_direct_action_catalog_v2','read_direct_action_catalog_v2','put_direct_action_catalog_v3','read_direct_action_catalog_v3','put_direct_event_catalog','read_direct_event_catalog','admit_installation','proof_key_flow','requires_installation_proof','installation_approval_status','installation_details','installation_precondition','uninstall_with_revision','disable_installation','request_installation_reapproval','reapproval_evidence','reapproval_result','discovery_anchors','publish_install_discovery','reject_install_discovery','claim_install_discovery','fail_install_discovery','finish_install_discovery','record_verified_release','stage_verified_release','can_stage_manifest','stage_manifest_release','catalog_descriptors','approve_snapshot','quarantine_lost_predecessor','rotation_intent','manage_secret','eligible_secret','secret_intent','claim_secret_intent','finish_secret_intent','binding_manager','create_secret_binding','read_secret_binding','inbound_binding','create_tenant_with_owner','update_membership','lock_verified_staff','audit_staff_binding_change','invite_tenant_for_hash','create_invite','list_invites','list_audit_entries','revoke_invite','require_invite_manager','accept_invite','append_contact_audit','create_crm_definition','create_contact_note','mutate_contact_attribute','set_contact_tag','set_contact_field')
                    AND (has_function_privilege('public', p.oid, 'EXECUTE') OR NOT p.prosecdef OR ('search_path=pg_catalog' = ANY(p.proconfig)) IS DISTINCT FROM true)
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform')
                      AND p.proname IN ('finish_direct_action_before_permit','retry_direct_action','read_direct_action_retry_context','recover_direct_action','complete_direct_action','read_direct_action_contract','read_direct_action_attempt_context','claim_direct_action','read_direct_action_lease','permit_direct_action','permit_direct_action_permanent_v1','unchecked_claim_direct_action','unchecked_read_direct_action_lease','unchecked_permit_direct_action','set_direct_action_grant','purge_direct_action_payload','enqueue_direct_action','ingress_direct_inbox_probe','ingress_direct_inbox_admit','dispatch_direct_event_claim','dispatch_direct_event_payload','dispatch_direct_event_complete','claim_direct_projection','read_direct_projection','publish_direct_projection','claim_direct_credential','publish_direct_credential','retry_direct_credential','direct_credential_cleanup_slot','expire_direct_credential','direct_cleanup_candidates','direct_recovery_metadata','direct_recovery_candidates','direct_recovery_terminal','list_direct_worker_tenants')
                      AND has_function_privilege(rolname,p.oid,'EXECUTE')
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_proc p WHERE p.pronamespace=to_regnamespace('integration')
                      AND p.proname IN ('probe_direct_inbox','lock_direct_inbox_authority','admit_direct_inbox','backfill_direct_projection','enqueue_direct_projection','rotate_direct_inbox_payload','challenge_role_separate','finish_initial_challenge','lock_challenge_approval','challenge_key','close_challenge','live_installation_authority','lock_provisioning_installation') AND has_function_privilege(rolname,p.oid,'EXECUTE')
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform')
                      AND to_regprocedure('platform.reapproval_result(uuid,uuid,text,text)') IS NOT NULL
                      AND p.proname IN ('request_installation_reapproval','reapproval_evidence','reapproval_result')
                      AND has_function_privilege(rolname,p.oid,'EXECUTE')
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform')
                      AND p.proname IN ('consume_initial_challenge','initial_challenge_preparation','seal_initial_challenge','initial_challenge_result','restart_initial_challenge','reserve_initial_challenge','initial_challenge_evidence','finish_initial_challenge','reconcile_publisher_revocation','approval_evidence','commit_install_approval','confirm_pending_proof_key','operator_provision_intent','enroll_outbound_registration','outbound_proof_attempt','finish_outbound_proof','outbound_proof_result','record_outbound_token_expiry','operator_outbound_intent','attest_outbound_retirement','enroll_publisher','revoke_publisher','discovery_anchors','publish_install_discovery','reject_install_discovery','claim_install_discovery','fail_install_discovery','finish_install_discovery','record_verified_release')
                      AND has_function_privilege(rolname,p.oid,'EXECUTE')
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_proc p WHERE p.pronamespace=to_regnamespace('platform')
                      AND (@require_contact_schema OR to_regprocedure('platform.mutate_contact_attribute(uuid,uuid,uuid,text,text,bigint,text,text,text)') IS NOT NULL)
                      AND (p.proname IN ('set_contact_tag','set_contact_field') OR
                        (p.proname='stage_manifest_release' AND to_regclass('integration.manifest_proofs') IS NOT NULL)) AND has_function_privilege(rolname,p.oid,'EXECUTE')
                  )
                  AND NOT EXISTS (
                    SELECT FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE (n.nspname='integration' AND c.relname IN ('direct_action_outbox','direct_action_attempt','direct_action_worker_authority','direct_action_grants','direct_action_grant_audit','direct_action_reconciliation','direct_event_subscription_revision','direct_event_subscriptions','direct_event_inbox','direct_event_work','direct_event_projection_work','direct_projection_checkpoint','direct_inbox_rotation_audit','direct_inbox_dedup_authority','direct_credential_bindings','direct_credential_operations','direct_connections','direct_event_catalog','direct_action_catalog','installations','credential_bindings','outbound_issuers','outbound_registrations','outbound_operator_scopes','outbound_verifiers','outbound_proofs','outbound_retirements','operator_provision_scopes','credential_work_holds','manifest_snapshots','manifest_proofs','staging_rollback_roles','publisher_anchors','publisher_anchor_audit','publisher_revocation_work','install_requests','discovery_work','installation_uninstalls','installation_challenges','challenge_remediations','challenge_attempt_commitments') AND (has_table_privilege(rolname,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER,MAINTAIN') OR has_any_column_privilege(rolname,c.oid,'SELECT,INSERT,UPDATE,REFERENCES')))
                       OR (n.nspname='crm' AND c.relname='contacts' AND has_table_privilege(rolname,c.oid,'DELETE,TRUNCATE,REFERENCES,TRIGGER'))
                       OR (n.nspname='crm' AND c.relname IN ('tags','contact_tags','custom_field_defs','contact_field_values','timeline_entries','timeline_positions') AND (has_table_privilege(rolname,c.oid,'INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER') OR has_any_column_privilege(rolname,c.oid,'INSERT,UPDATE,REFERENCES')))
                       OR (n.nspname='outbox' AND c.relname='events' AND (has_table_privilege(rolname,c.oid,'SELECT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER') OR has_any_column_privilege(rolname,c.oid,'SELECT,UPDATE,REFERENCES')))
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
                    WHERE n.nspname='platform' AND c.relname IN ('tenants','staff_bindings','invites')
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
