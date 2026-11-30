BEGIN;
CREATE TABLE membership_witness.revoke_claims (
    tenant uuid NOT NULL REFERENCES membership_witness.baselines(tenant),
    revision bigint NOT NULL CHECK(revision>0), operation bytea NOT NULL CHECK(octet_length(operation)=32),
    claim uuid NOT NULL UNIQUE DEFAULT gen_random_uuid(), prior_digest bytea NOT NULL CHECK(octet_length(prior_digest)=32),
    origin bytea NOT NULL CHECK(octet_length(origin)=32),
    receipt_metadata bytea NOT NULL CHECK(octet_length(receipt_metadata)=32),
    PRIMARY KEY(tenant,revision), UNIQUE(tenant,operation)
);
CREATE TABLE membership_witness.revoke_confirmations (
    claim uuid PRIMARY KEY REFERENCES membership_witness.revoke_claims(claim),
    after_digest bytea NOT NULL CHECK(octet_length(after_digest)=32),
    cancelled boolean NOT NULL DEFAULT false
);
-- Preserve the original function OID and verifier grants when enabling publication.
-- The enrollment digest is eligible for readback only before this tenant's first claim.
CREATE OR REPLACE FUNCTION membership_witness.matches(stream uuid,t uuid,fingerprint bytea) RETURNS boolean
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE position pg_lsn; deadline timestamptz;
BEGIN
    PERFORM membership_witness.require_durability();
    IF pg_current_xact_id_if_assigned() IS NOT NULL OR NOT EXISTS (
        SELECT FROM membership_witness.identity, membership_witness.baselines
        WHERE id=stream AND tenant=t AND digest=fingerprint
    ) OR EXISTS(SELECT FROM membership_witness.revoke_claims WHERE tenant=t) THEN RETURN false; END IF;
    position:=pg_current_wal_insert_lsn();
    deadline:=clock_timestamp()+interval '2 seconds';
    WHILE pg_current_wal_flush_lsn()<position LOOP
        IF clock_timestamp()>=deadline THEN RETURN false; END IF;
        PERFORM pg_sleep(0.01);
    END LOOP;
    RETURN NOT EXISTS(SELECT FROM membership_witness.revoke_claims WHERE tenant=t);
END $$;

CREATE FUNCTION membership_witness.history_revision(s uuid,t uuid,state bytea,history bytea,pending uuid,cancelling boolean)
RETURNS bigint LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog AS $$
    WITH baseline AS (
        SELECT b.digest FROM membership_witness.baselines b,membership_witness.identity i WHERE b.tenant=t AND i.id=s
    ), records AS (
        SELECT c.*,f.claim IS NULL AS unresolved,
            CASE WHEN f.claim IS NULL AND c.claim=pending THEN state ELSE f.after_digest END AS final_digest,
            CASE WHEN f.claim IS NULL AND c.claim=pending THEN cancelling ELSE f.cancelled END AS cancelled
        FROM membership_witness.revoke_claims c LEFT JOIN membership_witness.revoke_confirmations f USING(claim)
        WHERE c.tenant=t
    ), ordered AS (
        SELECT *, row_number() OVER w AS ordinal, lag(final_digest) OVER w AS previous FROM records WINDOW w AS (ORDER BY revision)
    ), summary AS (
        SELECT count(*) n, max(revision) last_revision,
            count(*) FILTER(WHERE unresolved) open_count,
            count(*) FILTER(WHERE unresolved AND claim=pending) desired_open,
            coalesce(bool_and(revision=ordinal AND final_digest IS NOT NULL AND final_digest<>prior_digest
              AND prior_digest=CASE WHEN ordinal=1 THEN (SELECT digest FROM baseline) ELSE previous END),true) valid,
            sha256(convert_to(coalesce(string_agg(encode(sha256(uuid_send(claim)||operation||prior_digest||origin||final_digest
               || CASE WHEN cancelled THEN decode('01','hex') ELSE decode('00','hex') || receipt_metadata END),'hex'),'' ORDER BY claim),''),'UTF8')) history_hash
        FROM ordered
    )
    SELECT n FROM summary,baseline WHERE valid AND history_hash=history
      AND state=coalesce((SELECT final_digest FROM ordered WHERE revision=last_revision),baseline.digest)
      AND ((pending IS NULL AND open_count=0) OR
           (pending IS NOT NULL AND open_count=1 AND desired_open=1 AND EXISTS(
             SELECT FROM ordered WHERE revision=last_revision AND claim=pending)));
$$;
CREATE FUNCTION membership_witness.verify_history(s uuid,t uuid,state bytea,history bytea)
RETURNS bigint LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE revision bigint; position pg_lsn;
BEGIN
    PERFORM membership_witness.require_durability();
    IF pg_current_xact_id_if_assigned() IS NOT NULL THEN RETURN NULL; END IF;
    revision:=membership_witness.history_revision(s,t,state,history,NULL,false);
    IF revision IS NULL THEN RETURN NULL; END IF;
    position:=pg_current_wal_insert_lsn();
    IF pg_current_wal_flush_lsn()<position THEN PERFORM pg_logical_emit_message(false,'crm_membership_commit_barrier',''::text,true); END IF;
    IF pg_current_wal_flush_lsn()<position THEN RETURN NULL; END IF;
    RETURN revision;
END $$;
REVOKE ALL ON FUNCTION membership_witness.history_revision(uuid,uuid,bytea,bytea,uuid,boolean),
    membership_witness.verify_history(uuid,uuid,bytea,bytea) FROM PUBLIC;

CREATE FUNCTION membership_witness.claim_revoke(stream uuid,t uuid,op bytea,prior bytea,original_primary bytea,local_history bytea,target_id uuid,expected bigint,iss text,subject_id text) RETURNS uuid
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE head bytea; last_revision bigint; assigned uuid;
BEGIN
    PERFORM membership_witness.require_durability();
    PERFORM set_config('synchronous_commit','on',true);
    IF current_setting('transaction_isolation')<>'read committed' OR NOT EXISTS(SELECT FROM membership_witness.identity WHERE id=stream)
       THEN RETURN NULL; END IF;
    SELECT digest INTO head FROM membership_witness.baselines WHERE tenant=t FOR UPDATE;
    IF NOT FOUND OR membership_witness.history_revision(stream,t,prior,local_history,NULL,false) IS NULL THEN RETURN NULL; END IF;
    SELECT c.revision,f.after_digest INTO last_revision,head FROM membership_witness.revoke_claims c
        LEFT JOIN membership_witness.revoke_confirmations f USING(claim) WHERE c.tenant=t ORDER BY c.revision DESC LIMIT 1;
    IF NOT FOUND THEN
        SELECT digest INTO head FROM membership_witness.baselines WHERE tenant=t;
        last_revision:=0;
    END IF;
    IF head IS DISTINCT FROM prior OR EXISTS(SELECT FROM membership_witness.revoke_claims WHERE tenant=t AND operation=op) THEN RETURN NULL; END IF;
    INSERT INTO membership_witness.revoke_claims(tenant,revision,operation,prior_digest,origin,receipt_metadata)
        VALUES(t,last_revision+1,op,prior,original_primary,
            sha256(convert_to(jsonb_build_array(target_id,expected,iss,subject_id)::text,'UTF8'))) RETURNING claim INTO assigned;
    RETURN assigned;
END $$;

CREATE FUNCTION membership_witness.confirm_revoke(stream uuid,t uuid,op bytea,assigned uuid,prior bytea,result bytea,local_history bytea) RETURNS void
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
    PERFORM membership_witness.require_durability();
    PERFORM set_config('synchronous_commit','on',true);
    IF NOT EXISTS(SELECT FROM membership_witness.identity WHERE id=stream)
       OR NOT EXISTS(SELECT FROM membership_witness.revoke_claims WHERE
           (tenant,operation,claim,prior_digest)=(t,op,assigned,prior)) OR result=prior THEN RETURN; END IF;
    IF membership_witness.history_revision(stream,t,result,local_history,assigned,false) IS NULL THEN RETURN; END IF;
    INSERT INTO membership_witness.revoke_confirmations(claim,after_digest) VALUES(assigned,result) ON CONFLICT DO NOTHING;
END $$;

CREATE FUNCTION membership_witness.revoke_observed(stream uuid,t uuid,op bytea,assigned uuid,prior bytea,result bytea)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE position pg_lsn;
BEGIN
    PERFORM membership_witness.require_durability();
    IF pg_current_xact_id_if_assigned() IS NOT NULL OR NOT EXISTS(SELECT FROM membership_witness.identity WHERE id=stream)
       OR NOT EXISTS(SELECT FROM membership_witness.revoke_claims c
          LEFT JOIN membership_witness.revoke_confirmations f USING(claim)
          WHERE (c.tenant,c.operation,c.claim,c.prior_digest)=(t,op,assigned,prior)
            AND NOT coalesce(f.cancelled,false) AND f.after_digest IS NOT DISTINCT FROM result
            AND NOT EXISTS(SELECT FROM membership_witness.revoke_claims n WHERE n.tenant=t AND n.revision>c.revision))
       THEN RETURN false; END IF;
    position:=pg_current_wal_insert_lsn();
    IF pg_current_wal_flush_lsn()<position THEN
        PERFORM pg_logical_emit_message(false,'crm_membership_commit_barrier',''::text,true);
    END IF;
    RETURN pg_current_wal_flush_lsn()>=position;
END $$;
CREATE FUNCTION membership_witness.cancellation_claim(stream uuid,t uuid,assigned uuid)
RETURNS TABLE(operation bytea,prior_digest bytea,origin bytea,terminal text,after_digest bytea)
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE visible_lsn pg_lsn;
BEGIN
    PERFORM membership_witness.require_durability();
    IF pg_current_xact_id_if_assigned() IS NOT NULL OR NOT EXISTS(SELECT FROM membership_witness.identity WHERE id=stream) THEN RETURN; END IF;
    RETURN QUERY SELECT c.operation,c.prior_digest,c.origin,
        CASE WHEN f.cancelled THEN 'cancelled' WHEN f.claim IS NOT NULL THEN 'applied' ELSE 'pending' END, f.after_digest
      FROM membership_witness.revoke_claims c LEFT JOIN membership_witness.revoke_confirmations f USING(claim)
      WHERE c.tenant=t AND c.claim=assigned AND NOT EXISTS(SELECT FROM membership_witness.revoke_claims later
          WHERE later.tenant=t AND later.revision>c.revision);
    visible_lsn:=pg_current_wal_insert_lsn();
    IF pg_current_wal_flush_lsn()<visible_lsn THEN PERFORM pg_logical_emit_message(false,'crm_membership_commit_barrier',''::text,true); END IF;
    IF pg_current_wal_flush_lsn()<visible_lsn THEN RAISE EXCEPTION 'MEMBERSHIP_CANCEL_UNVERIFIED'; END IF;
END $$;

CREATE FUNCTION membership_witness.cancel_revoke(stream uuid,t uuid,assigned uuid,op bytea,prior bytea,original_primary bytea,result bytea)
RETURNS void LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
    PERFORM membership_witness.require_durability();
    PERFORM set_config('synchronous_commit','on',true);
    IF current_setting('transaction_isolation')<>'read committed' OR NOT EXISTS(SELECT FROM membership_witness.identity WHERE id=stream)
        OR result=prior THEN RETURN; END IF;
    PERFORM 1 FROM membership_witness.baselines WHERE tenant=t FOR UPDATE;
    IF NOT EXISTS(SELECT FROM membership_witness.revoke_claims c
        WHERE (c.tenant,c.claim,c.operation,c.prior_digest,c.origin)=(t,assigned,op,prior,original_primary)
        AND NOT EXISTS(SELECT FROM membership_witness.revoke_claims n WHERE n.tenant=t AND n.revision>c.revision)) THEN RETURN; END IF;
    -- The same PK makes an applied and cancelled terminal outcome mutually exclusive.
    INSERT INTO membership_witness.revoke_confirmations(claim,after_digest,cancelled) VALUES(assigned,result,true) ON CONFLICT DO NOTHING;
END $$;
REVOKE ALL ON FUNCTION membership_witness.cancellation_claim(uuid,uuid,uuid),membership_witness.cancel_revoke(uuid,uuid,uuid,bytea,bytea,bytea,bytea) FROM PUBLIC;
REVOKE ALL ON FUNCTION membership_witness.claim_revoke(uuid,uuid,bytea,bytea,bytea,bytea,uuid,bigint,text,text),
    membership_witness.confirm_revoke(uuid,uuid,bytea,uuid,bytea,bytea,bytea),
    membership_witness.revoke_observed(uuid,uuid,bytea,uuid,bytea,bytea) FROM PUBLIC;
COMMIT;
