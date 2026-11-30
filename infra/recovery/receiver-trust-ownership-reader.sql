-- One-time isolated CRM installation by a cluster administrator. Fail on role-name collision.
BEGIN;
CREATE ROLE crm_trust_ownership_reader NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
GRANT USAGE ON SCHEMA platform,trust_witness_local TO crm_trust_ownership_reader;
GRANT SELECT(snapshot) ON platform.integration_receiver_trust_history TO crm_trust_ownership_reader;
GRANT SELECT(identity_hash,issuer,client_id,tenant_id,installation_id,generation_id)
    ON platform.integration_receiver_client_owners TO crm_trust_ownership_reader;

CREATE POLICY crm_trust_ownership_read_all ON platform.integration_receiver_client_owners
    FOR SELECT TO crm_trust_ownership_reader USING (true);

CREATE FUNCTION trust_witness_local.ownership_matches() RETURNS boolean
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog SET row_security=on AS $$
    WITH tenant_policy AS (
        SELECT $policy$(tenant_id = (NULLIF(current_setting('crm.tenant_id'::text, true), ''::text))::uuid)$policy$ AS predicate
    ), bindings AS (
        SELECT b->>'issuer' issuer,b->>'clientId' client_id,(b->>'tenantId')::uuid tenant_id,
               (b->>'installationId')::uuid installation_id,(b->>'generationId')::uuid generation_id
        FROM platform.integration_receiver_trust_history h
        CROSS JOIN LATERAL jsonb_array_elements(convert_from(h.snapshot,'UTF8')::jsonb->'bindings') b
    ), expected AS (
        SELECT sha256(convert_to(issuer,'UTF8')||decode('00','hex')||convert_to(client_id,'UTF8')) identity_hash,
               issuer,client_id,tenant_id,installation_id,generation_id FROM bindings
    ), actual AS (
        SELECT identity_hash,issuer,client_id,tenant_id,installation_id,generation_id
        FROM platform.integration_receiver_client_owners
    )
    SELECT NOT EXISTS ((TABLE expected EXCEPT TABLE actual) UNION ALL (TABLE actual EXCEPT TABLE expected))
       -- History is a global ledger in the reviewed CRM schema. RLS can hide an
       -- old binding from this reader while leaving it visible to the table owner.
       AND EXISTS (SELECT FROM pg_class WHERE oid='platform.integration_receiver_trust_history'::regclass
         AND NOT relrowsecurity AND NOT relforcerowsecurity)
       AND EXISTS (SELECT FROM pg_class WHERE oid='platform.integration_receiver_client_owners'::regclass
         AND relrowsecurity AND relforcerowsecurity)
       AND EXISTS (SELECT FROM pg_policy,tenant_policy WHERE polrelid='platform.integration_receiver_client_owners'::regclass
         AND polname='integration_receiver_client_owners_tenant' AND polpermissive AND polcmd='*'
         AND polroles=ARRAY[0::oid] AND pg_get_expr(polqual,polrelid)=predicate
         AND pg_get_expr(polwithcheck,polrelid)=predicate)
       -- A partly visible table must never be accepted, including a restored empty history.
       AND EXISTS (SELECT FROM pg_policy WHERE polrelid='platform.integration_receiver_client_owners'::regclass
         AND polname='crm_trust_ownership_read_all' AND polpermissive AND polcmd='r'
         AND polroles=ARRAY['crm_trust_ownership_reader'::regrole::oid] AND pg_get_expr(polqual,polrelid)='true'
         AND polwithcheck IS NULL)
       AND NOT EXISTS (SELECT FROM pg_policy WHERE polrelid='platform.integration_receiver_client_owners'::regclass
         AND polname NOT IN ('integration_receiver_client_owners_tenant','crm_trust_ownership_read_all'))
       AND EXISTS (SELECT FROM pg_trigger WHERE tgrelid='platform.integration_receiver_trust_history'::regclass
         AND tgname='integration_receiver_client_ownership_guard' AND tgenabled='A' AND tgtype=7
         AND tgfoid='platform.guard_integration_receiver_client_ownership()'::regprocedure
         AND tgqual IS NULL AND tgnargs=0 AND NOT tgisinternal);
$$;
REVOKE ALL ON FUNCTION trust_witness_local.ownership_matches() FROM PUBLIC;
ALTER FUNCTION trust_witness_local.ownership_matches() OWNER TO crm_trust_ownership_reader;
COMMIT;
