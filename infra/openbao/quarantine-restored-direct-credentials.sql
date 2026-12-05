-- Offline recovery only: keep all CRM clients, credential consumers and workers fenced.
-- Requires a superuser/BYPASSRLS recovery operator with complete cross-tenant visibility.
-- All restored direct credentials require reissue; no secret values are read or written here.
BEGIN;
SET LOCAL row_security = off;
LOCK TABLE integration.direct_connections, integration.direct_credential_operations,
    integration.direct_credential_bindings, audit.entries IN ACCESS EXCLUSIVE MODE;
DO $recovery$
DECLARE
    item record;
    correlation uuid := gen_random_uuid();
BEGIN
    IF NOT EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname=current_user AND (rolsuper OR rolbypassrls)) THEN
        RAISE EXCEPTION 'DIRECT_RESTORE_VISIBILITY_REQUIRED' USING ERRCODE='42501';
    END IF;
    FOR item IN
        SELECT tenant_id,connection_id FROM integration.direct_credential_bindings WHERE status='active'
        UNION
        SELECT tenant_id,connection_id FROM integration.direct_credential_operations WHERE state IN ('reserved','retry_required')
        ORDER BY tenant_id,connection_id
    LOOP
        PERFORM set_config('crm.tenant_id',item.tenant_id::text,true);
        -- Triggers run as the non-bypass migration owner and still enforce the current tenant.
        PERFORM set_config('row_security','on',true);
        UPDATE integration.direct_credential_bindings SET status='revoked'
            WHERE tenant_id=item.tenant_id AND connection_id=item.connection_id AND status='active';
        UPDATE integration.direct_credential_operations SET state='failed',reason_token='DIRECT_CREDENTIAL_RESTORE_QUARANTINED',
            status_correlation=correlation,lease_fence=NULL,lease_until=NULL
            WHERE tenant_id=item.tenant_id AND connection_id=item.connection_id AND state IN ('reserved','retry_required');
        UPDATE integration.direct_connections SET version=version+1 WHERE tenant_id=item.tenant_id AND id=item.connection_id;
        IF NOT FOUND THEN RAISE EXCEPTION 'DIRECT_RESTORE_QUARANTINE_INCONSISTENT' USING ERRCODE='23514'; END IF;
        INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),item.tenant_id,'system','restore','connection.credential_revoked',item.connection_id,
                'Restored credentials quarantined for reissue',correlation::text);
        PERFORM set_config('row_security','off',true);
    END LOOP;
    IF EXISTS (SELECT FROM integration.direct_credential_bindings WHERE status='active') OR
       EXISTS (SELECT FROM integration.direct_credential_operations WHERE state IN ('reserved','retry_required')) THEN
        RAISE EXCEPTION 'DIRECT_RESTORE_QUARANTINE_INCOMPLETE' USING ERRCODE='23514';
    END IF;
END $recovery$;
COMMIT;
