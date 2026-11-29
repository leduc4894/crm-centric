-- Apply as the independently deployed module database owner, not the CRM role.
-- The runtime receives EXECUTE on demo.apply_echo and no direct table writes.
BEGIN;
CREATE SCHEMA demo;
CREATE TABLE demo.installation (
    singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),
    id uuid NOT NULL UNIQUE CHECK(id<>'00000000-0000-0000-0000-000000000000'::uuid)
);
CREATE TABLE demo.members (
    installation_id uuid NOT NULL REFERENCES demo.installation(id) ON DELETE RESTRICT,
    external_id text NOT NULL CHECK(char_length(external_id) BETWEEN 1 AND 256),
    active boolean NOT NULL DEFAULT true,
    PRIMARY KEY(installation_id,external_id)
);
CREATE TABLE demo.echo_effects (
    installation_id uuid NOT NULL,
    action_run_id uuid NOT NULL CHECK(action_run_id<>'00000000-0000-0000-0000-000000000000'::uuid),
    external_id text NOT NULL,
    request_hash text NOT NULL CHECK(request_hash ~ '^[a-f0-9]{64}$'),
    message text NOT NULL CHECK(char_length(message) BETWEEN 1 AND 500),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY(installation_id,action_run_id),
    FOREIGN KEY(installation_id,external_id) REFERENCES demo.members(installation_id,external_id) ON DELETE RESTRICT
);
REVOKE ALL ON SCHEMA demo FROM PUBLIC;
REVOKE ALL ON demo.installation,demo.members,demo.echo_effects FROM PUBLIC;
CREATE FUNCTION demo.apply_echo(p_installation uuid,p_run uuid,p_hash text,p_external_id text,p_message text)
RETURNS TABLE(outcome text,result_message text) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
DECLARE v_hash text; v_message text;
BEGIN
    IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' OR
       p_installation IS NULL OR p_run IS NULL OR p_run='00000000-0000-0000-0000-000000000000'::uuid OR
       p_hash IS NULL OR p_hash !~ '^[a-f0-9]{64}$' OR p_external_id IS NULL OR char_length(p_external_id) NOT BETWEEN 1 AND 256 OR
       p_message IS NULL OR char_length(p_message) NOT BETWEEN 1 AND 500 THEN RETURN; END IF;
    PERFORM set_config('synchronous_commit','on',true);
    PERFORM FROM demo.installation i WHERE i.singleton AND i.id=p_installation FOR SHARE;
    IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::text; RETURN; END IF;
    PERFORM FROM demo.members m WHERE m.installation_id=p_installation AND m.external_id=p_external_id AND m.active FOR SHARE;
    IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::text; RETURN; END IF;
    INSERT INTO demo.echo_effects(installation_id,action_run_id,external_id,request_hash,message)
      VALUES(p_installation,p_run,p_external_id,p_hash,p_message) ON CONFLICT DO NOTHING;
    IF FOUND THEN RETURN QUERY SELECT 'created'::text,p_message; RETURN; END IF;
    SELECT e.request_hash,e.message INTO v_hash,v_message FROM demo.echo_effects e WHERE e.installation_id=p_installation AND e.action_run_id=p_run;
    IF NOT FOUND OR v_hash<>p_hash THEN RETURN QUERY SELECT 'conflict'::text,NULL::text; RETURN; END IF;
    RETURN QUERY SELECT 'replayed'::text,v_message;
END $f$;
REVOKE ALL ON FUNCTION demo.apply_echo(uuid,uuid,text,text,text) FROM PUBLIC;
COMMIT;
