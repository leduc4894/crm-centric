-- Offline recovery only. Require complete visibility or abort before committing.
BEGIN;
SET LOCAL row_security = off;
LOCK TABLE integration.credential_bindings IN ACCESS EXCLUSIVE MODE;
DO $recovery$
DECLARE
    binding record;
    correlation uuid := gen_random_uuid();
BEGIN
    FOR binding IN
        SELECT tenant_id, installation_id, reference_id
        FROM integration.credential_bindings
        WHERE status NOT IN ('quarantined', 'revoked')
        ORDER BY tenant_id, installation_id, reference_id
    LOOP
        PERFORM set_config('crm.tenant_id', binding.tenant_id::text, true);
        IF platform.recover_secret(binding.tenant_id, binding.installation_id,
                binding.reference_id, false, correlation) IS DISTINCT FROM true THEN
            RAISE EXCEPTION 'RECOVERY_QUARANTINE_FAILED %', correlation;
        END IF;
    END LOOP;
    IF EXISTS (SELECT FROM integration.credential_bindings WHERE status NOT IN ('quarantined', 'revoked')) THEN
        RAISE EXCEPTION 'RECOVERY_INCOMPLETE %', correlation;
    END IF;
END
$recovery$;
COMMIT;
