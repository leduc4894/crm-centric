-- One-time isolated CRM installation by a cluster administrator. Fail on role-name collision.
BEGIN;
SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('crm.receiver-trust.cutover',0));
-- The independent enrollment administrator owns this schema. The CRM publisher receives only the boolean read.
CREATE SCHEMA trust_witness_guard;
REVOKE ALL ON SCHEMA trust_witness_guard FROM PUBLIC;
CREATE TABLE trust_witness_guard.cutover(singleton boolean PRIMARY KEY CHECK(singleton),
    stream uuid NOT NULL CHECK(stream<>'00000000-0000-0000-0000-000000000000'::uuid));
REVOKE ALL ON trust_witness_guard.cutover FROM PUBLIC;
CREATE FUNCTION trust_witness_guard.pin_stream(s uuid) RETURNS boolean
LANGUAGE plpgsql STRICT SECURITY INVOKER SET search_path=pg_catalog AS $$
BEGIN
    PERFORM set_config('synchronous_commit','on',true);
    INSERT INTO trust_witness_guard.cutover VALUES(true,s) ON CONFLICT DO NOTHING;
    RETURN EXISTS(SELECT FROM trust_witness_guard.cutover WHERE stream=s);
END $$;
CREATE FUNCTION trust_witness_guard.stream_matches(s uuid) RETURNS boolean
LANGUAGE sql STABLE STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
    SELECT EXISTS(SELECT FROM trust_witness_guard.cutover WHERE stream=s);
$$;
REVOKE ALL ON FUNCTION trust_witness_guard.pin_stream(uuid),trust_witness_guard.stream_matches(uuid) FROM PUBLIC;
DO $grant$
DECLARE publisher name;
BEGIN
    SELECT pg_get_userbyid(nspowner) INTO STRICT publisher FROM pg_namespace WHERE nspname='platform';
    IF publisher=current_user OR EXISTS (SELECT FROM pg_database WHERE datname=current_database()
        AND pg_has_role(publisher,datdba,'MEMBER')) OR pg_has_role(publisher,current_user,'MEMBER')
        OR EXISTS (SELECT FROM pg_roles WHERE rolname=publisher AND (rolsuper OR rolcreaterole)) THEN
        RAISE EXCEPTION 'RECEIVER_TRUST_CUTOVER_OWNER_UNSAFE';
    END IF;
    EXECUTE format('GRANT USAGE ON SCHEMA trust_witness_guard TO %I',publisher);
    EXECUTE format('GRANT EXECUTE ON FUNCTION trust_witness_guard.stream_matches(uuid) TO %I',publisher);
END $grant$;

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
