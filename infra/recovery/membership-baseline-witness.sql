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
CREATE FUNCTION membership_witness.enroll(stream uuid, t uuid, fingerprint bytea) RETURNS void
LANGUAGE sql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
    INSERT INTO membership_witness.baselines(tenant,digest)
      SELECT t,fingerprint FROM membership_witness.identity WHERE id=stream
      ON CONFLICT (tenant) DO NOTHING;
$$;
CREATE FUNCTION membership_witness.matches(stream uuid, t uuid, fingerprint bytea) RETURNS boolean
LANGUAGE sql STABLE STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
    SELECT EXISTS (SELECT FROM membership_witness.identity, membership_witness.baselines
                   WHERE id=stream AND tenant=t AND digest=fingerprint);
$$;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA membership_witness FROM PUBLIC;
COMMIT;
