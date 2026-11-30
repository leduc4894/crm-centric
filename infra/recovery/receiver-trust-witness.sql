-- Install once in a dedicated witness database as its independent schema owner.
-- No grants to CRM roles. Grant only the coordinator the documented capability.
BEGIN;
CREATE SCHEMA trust_witness;
REVOKE ALL ON SCHEMA trust_witness FROM PUBLIC;
CREATE TABLE trust_witness.stream (
    singleton boolean PRIMARY KEY CHECK(singleton), id uuid UNIQUE NOT NULL
);
INSERT INTO trust_witness.stream VALUES (true,gen_random_uuid());
CREATE TABLE trust_witness.claims (
    revision bigint NOT NULL CHECK(revision>0),
    operation uuid NOT NULL UNIQUE CHECK(operation <> '00000000-0000-0000-0000-000000000000'),
    digest bytea NOT NULL CHECK(octet_length(digest)=32),
    predecessor bigint GENERATED ALWAYS AS (NULLIF(revision-1,0)) STORED,
    UNIQUE(revision,operation)
);
CREATE TABLE trust_witness.confirmations (
    revision bigint PRIMARY KEY, operation uuid NOT NULL UNIQUE,
    FOREIGN KEY(revision,operation) REFERENCES trust_witness.claims(revision,operation)
);
CREATE TABLE trust_witness.rejections (
    operation uuid PRIMARY KEY REFERENCES trust_witness.claims(operation)
);
ALTER TABLE trust_witness.claims ADD FOREIGN KEY(predecessor) REFERENCES trust_witness.confirmations(revision);
REVOKE ALL ON ALL TABLES IN SCHEMA trust_witness FROM PUBLIC;

CREATE FUNCTION trust_witness.record(p_stream uuid,p_revision bigint,p_operation uuid,p_digest bytea,p_action integer)
RETURNS integer LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
    IF current_setting('transaction_isolation') <> 'read committed'
       OR current_setting('fsync') <> 'on' OR current_setting('full_page_writes') <> 'on'
       OR NOT EXISTS(SELECT FROM trust_witness.stream WHERE id=p_stream)
       OR p_revision IS NULL OR p_revision<=0 OR p_operation IS NULL OR p_digest IS NULL
       OR octet_length(p_digest)<>32 OR p_action IS NULL OR p_action NOT IN (1,2,3) THEN RETURN 0; END IF;
    PERFORM set_config('synchronous_commit','on',true);
    -- Serialize decisions on this small independent stream; no CRM connection is used.
    PERFORM 1 FROM trust_witness.stream WHERE id=p_stream FOR UPDATE;
    IF p_action=1 THEN
        INSERT INTO trust_witness.claims(revision,operation,digest)
        SELECT p_revision,p_operation,p_digest
        WHERE (p_revision=1 OR EXISTS(SELECT FROM trust_witness.confirmations WHERE revision=p_revision-1))
          AND NOT EXISTS(SELECT FROM trust_witness.claims c WHERE c.revision=p_revision
                         AND NOT EXISTS(SELECT FROM trust_witness.rejections r WHERE r.operation=c.operation))
        ON CONFLICT DO NOTHING;
    END IF;
    IF NOT EXISTS(SELECT FROM trust_witness.claims WHERE revision=p_revision AND operation=p_operation AND digest=p_digest)
       THEN RETURN 0; END IF;
    IF EXISTS(SELECT FROM trust_witness.rejections WHERE operation=p_operation) THEN RETURN 3; END IF;
    IF EXISTS(SELECT FROM trust_witness.confirmations WHERE revision=p_revision AND operation=p_operation) THEN RETURN 2; END IF;
    IF p_action=3 THEN
        INSERT INTO trust_witness.rejections VALUES(p_operation);
        RETURN 3;
    END IF;
    IF p_action=2 THEN
        INSERT INTO trust_witness.confirmations VALUES(p_revision,p_operation);
        RETURN 2;
    END IF;
    RETURN 1;
END $$;
REVOKE ALL ON FUNCTION trust_witness.record(uuid,bigint,uuid,bytea,integer) FROM PUBLIC;
COMMIT;
