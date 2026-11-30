BEGIN;
CREATE SCHEMA membership_witness;
REVOKE ALL ON SCHEMA membership_witness FROM PUBLIC;
CREATE TABLE membership_witness.identity (
    singleton boolean PRIMARY KEY CHECK(singleton),
    id uuid NOT NULL UNIQUE DEFAULT gen_random_uuid()
);
INSERT INTO membership_witness.identity(singleton) VALUES (true);
CREATE TABLE membership_witness.baselines (
    tenant uuid PRIMARY KEY,
    digest bytea NOT NULL CHECK(octet_length(digest)=32)
);
CREATE FUNCTION membership_witness.require_durability() RETURNS void
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
BEGIN
    IF current_setting('fsync') <> 'on' OR current_setting('full_page_writes') <> 'on'
       OR pg_is_in_recovery() THEN
        RAISE EXCEPTION 'MEMBERSHIP_WITNESS_DURABILITY_UNSAFE' USING ERRCODE = '55000';
    END IF;
END
$$;
CREATE FUNCTION membership_witness.check_commit() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
    PERFORM membership_witness.require_durability();
    IF current_setting('synchronous_commit') <> 'on' THEN
        RAISE EXCEPTION 'MEMBERSHIP_WITNESS_DURABILITY_UNSAFE' USING ERRCODE = '55000';
    END IF;
    RETURN NULL;
END
$$;
CREATE CONSTRAINT TRIGGER check_baseline_commit AFTER INSERT ON membership_witness.baselines
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION membership_witness.check_commit();

CREATE FUNCTION membership_witness.enroll(stream uuid, t uuid, fingerprint bytea) RETURNS void
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
    PERFORM membership_witness.require_durability();
    PERFORM set_config('synchronous_commit','on',true);
    INSERT INTO membership_witness.baselines(tenant,digest)
      SELECT t,fingerprint FROM membership_witness.identity WHERE id=stream
      ON CONFLICT (tenant) DO NOTHING;
END
$$;
CREATE FUNCTION membership_witness.matches(stream uuid, t uuid, fingerprint bytea) RETURNS boolean
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE flush_target pg_lsn; deadline timestamptz;
BEGIN
    PERFORM membership_witness.require_durability();
    IF pg_current_xact_id_if_assigned() IS NOT NULL OR NOT EXISTS (
        SELECT FROM membership_witness.identity, membership_witness.baselines
        WHERE id=stream AND tenant=t AND digest=fingerprint
    ) THEN RETURN false; END IF;
    -- The visible enrollment committed before this position. Verify it was
    -- flushed even if a direct enrollment caller changed transaction settings.
    flush_target := pg_current_wal_insert_lsn();
    deadline := clock_timestamp() + interval '2 seconds';
    WHILE pg_current_wal_flush_lsn() < flush_target LOOP
        IF clock_timestamp() >= deadline THEN RETURN false; END IF;
        PERFORM pg_sleep(0.01);
    END LOOP;
    RETURN true;
END
$$;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA membership_witness FROM PUBLIC;
COMMIT;
