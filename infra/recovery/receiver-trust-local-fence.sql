-- Optional experiment only. Install as the existing CRM trust schema owner.
BEGIN ISOLATION LEVEL READ COMMITTED;
SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended('crm.receiver-trust.cutover',0));
LOCK TABLE platform.integration_receiver_trust_head,platform.integration_receiver_trust_history IN SHARE ROW EXCLUSIVE MODE;
DO $$ BEGIN
    IF EXISTS(SELECT FROM platform.integration_receiver_trust_history) THEN RAISE EXCEPTION 'RECEIVER_TRUST_ENROLLMENT_REQUIRED'; END IF;
END $$;
CREATE SCHEMA trust_witness_local;
REVOKE ALL ON SCHEMA trust_witness_local FROM PUBLIC;
CREATE TABLE trust_witness_local.rejections (
    operation uuid PRIMARY KEY, stream uuid NOT NULL, revision bigint NOT NULL CHECK(revision>0),
    digest bytea NOT NULL CHECK(octet_length(digest)=32)
);
REVOKE ALL ON trust_witness_local.rejections FROM PUBLIC;
CREATE FUNCTION trust_witness_local.apply(p_stream uuid,p_revision bigint,p_operation uuid,p_snapshot bytea)
RETURNS integer LANGUAGE plpgsql SET search_path=pg_catalog AS $$
DECLARE d bytea:=sha256(p_snapshot); message text; applied bigint;
BEGIN
    IF p_stream IS NULL OR NOT trust_witness_guard.stream_matches(p_stream) OR p_operation IS NULL OR p_revision IS NULL OR p_revision<=0
       OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' THEN RETURN 0; END IF;
    PERFORM set_config('synchronous_commit','on',true);
    -- Serialize every delivery/retry of this operation until its local COMMIT.
    PERFORM pg_advisory_xact_lock(hashtextextended(p_operation::text,13579));
    IF EXISTS(SELECT FROM trust_witness_local.rejections WHERE operation=p_operation) THEN
        IF EXISTS(SELECT FROM trust_witness_local.rejections WHERE operation=p_operation AND stream=p_stream
                  AND revision=p_revision AND digest=d) THEN RETURN 3; END IF;
        RETURN 0;
    END IF;
    IF EXISTS(SELECT FROM platform.integration_receiver_trust_history WHERE revision=p_revision
              AND correlation_id=p_operation AND content_hash=d AND snapshot=p_snapshot) THEN RETURN 1; END IF;
    BEGIN
        applied:=platform.replace_integration_receiver_trust(p_snapshot,p_revision-1,p_operation);
    EXCEPTION WHEN raise_exception THEN
        GET STACKED DIAGNOSTICS message=MESSAGE_TEXT;
        IF message<>'INTEGRATION_CLIENT_OWNERSHIP_CONFLICT' THEN RAISE; END IF;
        -- Replacing the head and every trigger side effect rolled back to this subtransaction.
        INSERT INTO trust_witness_local.rejections VALUES(p_operation,p_stream,p_revision,d);
        RETURN 3;
    END;
    RETURN CASE WHEN applied=p_revision THEN 1 ELSE 0 END;
END $$;
REVOKE ALL ON FUNCTION trust_witness_local.apply(uuid,bigint,uuid,bytea) FROM PUBLIC;
COMMIT;
