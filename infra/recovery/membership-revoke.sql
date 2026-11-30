BEGIN;
CREATE TABLE membership_cutover.revoke_receipts (
    tenant uuid NOT NULL, operation bytea NOT NULL CHECK(octet_length(operation)=32),
    claim uuid NOT NULL UNIQUE, target uuid NOT NULL, prior_version bigint NOT NULL,
    actor_issuer text NOT NULL, actor_subject text NOT NULL, prior_digest bytea NOT NULL,
    after_digest bytea, origin bytea NOT NULL CHECK(octet_length(origin)=32), PRIMARY KEY(tenant,operation)
);
CREATE TABLE membership_cutover.revoke_in_progress (
    xid xid8 PRIMARY KEY, tenant uuid NOT NULL, target uuid NOT NULL, prior_version bigint NOT NULL
);

CREATE TABLE membership_cutover.primary_identity (
    singleton boolean PRIMARY KEY CHECK(singleton), id uuid NOT NULL UNIQUE DEFAULT gen_random_uuid()
);
INSERT INTO membership_cutover.primary_identity(singleton) VALUES(true);
CREATE TABLE membership_cutover.cancelled_revokes (
    claim uuid PRIMARY KEY, tenant uuid NOT NULL, operation bytea NOT NULL,
    prior_digest bytea NOT NULL, origin bytea NOT NULL, after_digest bytea, UNIQUE(tenant,operation)
);
CREATE FUNCTION membership_cutover.primary_origin() RETURNS bytea
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog AS $$
    SELECT sha256(convert_to(jsonb_build_array(id,db.oid,extract(epoch FROM pg_postmaster_start_time()),
              left(pg_walfile_name(pg_current_wal_lsn()),8))::text,'UTF8'))
    FROM membership_cutover.primary_identity,pg_database db WHERE db.datname=current_database() AND NOT pg_is_in_recovery();
$$;
CREATE FUNCTION membership_cutover.publication_digest(t uuid) RETURNS bytea
LANGUAGE sql STABLE STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
    SELECT CASE WHEN fences IS NULL THEN snapshot ELSE sha256(snapshot || sha256(convert_to(fences,'UTF8'))) END
    FROM (SELECT membership_cutover.digest(t) snapshot,
       (SELECT string_agg(claim::text || encode(operation,'hex') || encode(prior_digest,'hex') || encode(origin,'hex'),'' ORDER BY claim)
          FROM membership_cutover.cancelled_revokes WHERE tenant=t) fences) s;
$$;
CREATE TABLE membership_cutover.revoke_permits (
    claim uuid PRIMARY KEY, tenant uuid NOT NULL, target uuid NOT NULL, prior_version bigint NOT NULL,
    issuer text NOT NULL, subject text NOT NULL, operation bytea NOT NULL CHECK(octet_length(operation)=32),
    prior_digest bytea NOT NULL CHECK(octet_length(prior_digest)=32), expires timestamptz NOT NULL, origin bytea NOT NULL,
    UNIQUE(tenant,operation)
);
-- Hash only fixed-width, independently witnessed fields. UUID order is independent of database collation.
CREATE FUNCTION membership_cutover.history_digest(t uuid) RETURNS bytea
LANGUAGE sql STABLE STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
    SELECT CASE WHEN count(*)=count(after_digest) THEN
        sha256(convert_to(coalesce(string_agg(encode(sha256(uuid_send(claim)||operation||prior_digest||origin||after_digest||kind),'hex'),
          '' ORDER BY claim),''),'UTF8')) END
    FROM (SELECT claim,operation,prior_digest,origin,after_digest,decode('00','hex') ||
              sha256(convert_to(jsonb_build_array(target,prior_version,actor_issuer,actor_subject)::text,'UTF8')) kind
          FROM membership_cutover.revoke_receipts WHERE tenant=t
          UNION ALL SELECT claim,operation,prior_digest,origin,after_digest,decode('01','hex')
          FROM membership_cutover.cancelled_revokes WHERE tenant=t) ledger;
$$;
CREATE FUNCTION membership_cutover.recovery_snapshot(t uuid) RETURNS TABLE(state bytea,history bytea)
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE position pg_lsn;
BEGIN
    IF current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' OR pg_is_in_recovery()
       OR pg_current_xact_id_if_assigned() IS NOT NULL THEN RETURN; END IF;
    RETURN QUERY SELECT membership_cutover.publication_digest(t),membership_cutover.history_digest(t)
       WHERE NOT EXISTS(SELECT FROM membership_cutover.revoke_permits WHERE tenant=t)
         AND NOT EXISTS(SELECT FROM membership_cutover.revoke_in_progress WHERE tenant=t);
    position:=pg_current_wal_insert_lsn();
    IF pg_current_wal_flush_lsn()<position THEN PERFORM pg_logical_emit_message(false,'crm_membership_commit_barrier',''::text,true); END IF;
    IF pg_current_wal_flush_lsn()<position THEN RAISE EXCEPTION 'MEMBERSHIP_RECOVERY_UNVERIFIED'; END IF;
END $$;
REVOKE ALL ON FUNCTION membership_cutover.history_digest(uuid),membership_cutover.recovery_snapshot(uuid) FROM PUBLIC;

CREATE FUNCTION membership_cutover.has_unmatched_work(t uuid,allowed_claim uuid) RETURNS boolean
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog AS $$
    SELECT EXISTS(SELECT FROM membership_cutover.revoke_permits WHERE tenant=t AND claim IS DISTINCT FROM allowed_claim)
        OR EXISTS(SELECT FROM membership_cutover.revoke_in_progress WHERE tenant=t);
$$;
REVOKE ALL ON FUNCTION membership_cutover.has_unmatched_work(uuid,uuid) FROM PUBLIC;

CREATE FUNCTION membership_cutover.install_revoke(t uuid, target_id uuid, expected bigint, iss text, subject_id text,
    op bytea, claim_id uuid, before_hash bytea, valid_until timestamptz, original_primary bytea) RETURNS void
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
    PERFORM pg_advisory_xact_lock(hashtextextended('crm.membership:' || t::text,0));
    IF current_setting('transaction_isolation')<>'read committed' OR EXISTS(SELECT FROM membership_cutover.cancelled_revokes
            WHERE claim=claim_id OR (tenant,operation)=(t,op)) THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_FENCED'; END IF;
    IF membership_cutover.has_unmatched_work(t,NULL) THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_UNVERIFIED'; END IF;
    IF membership_cutover.primary_origin() IS DISTINCT FROM original_primary OR valid_until<=clock_timestamp() OR valid_until>clock_timestamp()+interval '60 seconds'
       OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
       THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_PERMIT_INVALID'; END IF;
    PERFORM set_config('synchronous_commit','on',true);
    INSERT INTO membership_cutover.revoke_permits VALUES(claim_id,t,target_id,expected,iss,subject_id,op,before_hash,valid_until,original_primary);
END $$;

CREATE OR REPLACE FUNCTION membership_cutover.reject_frozen_write() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE frozen_tenant CONSTANT uuid := TG_ARGV[0]::uuid;
BEGIN
    IF TG_OP='UPDATE' AND TG_TABLE_SCHEMA='platform' AND TG_TABLE_NAME='memberships' THEN
        IF OLD.tenant_id=frozen_tenant AND OLD.status='active' AND OLD.role<>'owner' AND NEW.status='inactive'
           AND NEW.version=OLD.version+1 AND (to_jsonb(NEW)-'status'-'version')=(to_jsonb(OLD)-'status'-'version')
           AND EXISTS (SELECT FROM membership_cutover.revoke_in_progress p WHERE p.xid=pg_current_xact_id_if_assigned()
                       AND (p.tenant,p.target,p.prior_version)=(OLD.tenant_id,OLD.id,OLD.version)) THEN RETURN NULL; END IF;
    END IF;
    IF (TG_OP<>'INSERT' AND OLD.tenant_id=frozen_tenant) OR (TG_OP<>'DELETE' AND NEW.tenant_id=frozen_tenant) THEN
        RAISE EXCEPTION 'MEMBERSHIP_CUTOVER_FROZEN' USING ERRCODE='55000';
    END IF;
    RETURN NULL;
END $$;

CREATE FUNCTION membership_cutover.apply_revoke(t uuid, target_id uuid, expected bigint, iss text, subject_id text,
    op bytea, claim_id uuid, before_hash bytea, valid_until timestamptz) RETURNS void
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog SET row_security=off AS $$
DECLARE outcome text; after_hash bytea;
BEGIN
    IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR
       current_setting('full_page_writes')<>'on' THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_UNSAFE'; END IF;
    PERFORM set_config('synchronous_commit','on',true);
    PERFORM pg_advisory_xact_lock(hashtextextended('crm.membership:' || t::text,0));
    IF EXISTS(SELECT FROM membership_cutover.cancelled_revokes WHERE claim=claim_id OR (tenant,operation)=(t,op)) THEN
        RAISE EXCEPTION 'MEMBERSHIP_REVOKE_FENCED'; END IF;
    IF membership_cutover.has_unmatched_work(t,claim_id) THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_UNVERIFIED'; END IF;
    PERFORM set_config('crm.tenant_id',t::text,true);
    IF valid_until <= clock_timestamp() OR valid_until > clock_timestamp()+interval '60 seconds'
       OR membership_cutover.publication_digest(t) IS DISTINCT FROM before_hash OR octet_length(before_hash)<>32
       OR NOT platform.lock_active_membership(iss,subject_id,t) OR NOT platform.lock_verified_staff(iss,subject_id)
       OR NOT EXISTS (SELECT FROM platform.memberships m WHERE m.tenant_id=t AND m.id=target_id
            AND (m.issuer,m.subject)<>(iss,subject_id) AND m.status='active' AND m.role<>'owner' AND m.version=expected)
       THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_DENIED'; END IF;
    DELETE FROM membership_cutover.revoke_permits WHERE origin=membership_cutover.primary_origin() AND (claim,tenant,target,prior_version,issuer,subject,operation,prior_digest,expires)=
        (claim_id,t,target_id,expected,iss,subject_id,op,before_hash,valid_until);
    IF NOT FOUND THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_PERMIT_INVALID'; END IF;
    INSERT INTO membership_cutover.revoke_receipts VALUES (t,op,claim_id,target_id,expected,iss,subject_id,before_hash,NULL,membership_cutover.primary_origin());
    INSERT INTO membership_cutover.revoke_in_progress VALUES(pg_current_xact_id(),t,target_id,expected);
    SELECT result.outcome INTO outcome FROM platform.update_membership(t,target_id,expected,NULL,'inactive',iss,subject_id,claim_id::text) result;
    IF outcome IS DISTINCT FROM 'updated' THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_DENIED'; END IF;
    DELETE FROM membership_cutover.revoke_in_progress WHERE xid=pg_current_xact_id();
    after_hash:=membership_cutover.publication_digest(t);
    IF after_hash IS NULL OR after_hash=before_hash OR clock_timestamp()>=valid_until THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_UNVERIFIED'; END IF;
    UPDATE membership_cutover.revoke_receipts SET after_digest=after_hash WHERE tenant=t AND operation=op;
END $$;

CREATE FUNCTION membership_cutover.revoke_state(t uuid, target_id uuid, expected bigint, iss text, subject_id text, op bytea)
RETURNS TABLE(digest bytea, eligible boolean, claim uuid, prior_digest bytea, after_digest bytea, origin bytea, history bytea)
LANGUAGE plpgsql VOLATILE STRICT SECURITY DEFINER SET search_path=pg_catalog SET row_security=off AS $$
BEGIN
    IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_UNVERIFIED'; END IF;
    PERFORM pg_advisory_xact_lock(hashtextextended('crm.membership:' || t::text,0));
    RETURN QUERY SELECT membership_cutover.publication_digest(t),
        NOT membership_cutover.has_unmatched_work(t,NULL) AND EXISTS(SELECT FROM platform.memberships m WHERE m.tenant_id=t AND m.id=target_id AND m.role<>'owner'
               AND m.status='active' AND m.version=expected AND (m.issuer,m.subject)<>(iss,subject_id)),
        r.claim,r.prior_digest,r.after_digest,membership_cutover.primary_origin(),membership_cutover.history_digest(t)
    FROM platform.tenants tenant
    LEFT JOIN membership_cutover.revoke_receipts r ON r.tenant=t AND r.operation=op
        AND (r.target,r.prior_version,r.actor_issuer,r.actor_subject)=(target_id,expected,iss,subject_id)
    WHERE tenant.id=t AND tenant.status='active' AND EXISTS(SELECT FROM platform.memberships m
        WHERE (m.tenant_id,m.issuer,m.subject)=(t,iss,subject_id) AND m.status='active' AND m.role IN ('admin','owner'))
        AND EXISTS(SELECT FROM platform.staff_bindings s WHERE (s.issuer,s.subject)=(iss,subject_id) AND s.status='active');
END $$;
CREATE FUNCTION membership_cutover.revoke_observed(t uuid, op bytea, assigned uuid, result bytea)
RETURNS boolean LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog SET row_security=off AS $$
DECLARE position pg_lsn;
BEGIN
    IF current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' OR pg_is_in_recovery()
       OR pg_current_xact_id_if_assigned() IS NOT NULL OR membership_cutover.publication_digest(t) IS DISTINCT FROM result
       OR NOT EXISTS(SELECT FROM membership_cutover.revoke_receipts WHERE
            (tenant,operation,claim,after_digest)=(t,op,assigned,result)) THEN RETURN false; END IF;
    position:=pg_current_wal_insert_lsn();
    IF pg_current_wal_flush_lsn()<position THEN
        PERFORM pg_logical_emit_message(false,'crm_membership_commit_barrier',''::text,true);
    END IF;
    RETURN pg_current_wal_flush_lsn()>=position;
END $$;
CREATE FUNCTION membership_cutover.fence_revoke(t uuid, op bytea, assigned uuid, prior bytea, original_primary bytea)
RETURNS text LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
    IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on'
       OR current_setting('full_page_writes')<>'on' THEN RETURN 'unverified'; END IF;
    PERFORM set_config('synchronous_commit','on',true);
    PERFORM pg_advisory_xact_lock(hashtextextended('crm.membership:' || t::text,0));
    IF membership_cutover.primary_origin() IS DISTINCT FROM original_primary THEN RETURN 'unverified'; END IF;
    IF EXISTS(SELECT FROM membership_cutover.revoke_receipts WHERE (tenant,operation,claim,prior_digest)=(t,op,assigned,prior))
       THEN RETURN 'receipt_exists'; END IF;
    IF EXISTS(SELECT FROM membership_cutover.cancelled_revokes WHERE (tenant,operation,claim,prior_digest,origin)=(t,op,assigned,prior,original_primary))
       THEN RETURN 'fenced'; END IF;
    IF membership_cutover.publication_digest(t) IS DISTINCT FROM prior OR octet_length(op)<>32 OR octet_length(prior)<>32
       OR EXISTS(SELECT FROM membership_cutover.revoke_receipts WHERE claim=assigned OR (tenant,operation)=(t,op))
       THEN RETURN 'unverified'; END IF;
    INSERT INTO membership_cutover.cancelled_revokes VALUES(assigned,t,op,prior,original_primary,NULL);
    UPDATE membership_cutover.cancelled_revokes SET after_digest=membership_cutover.publication_digest(t) WHERE claim=assigned;
    DELETE FROM membership_cutover.revoke_permits WHERE (tenant,operation,claim)=(t,op,assigned);
    RETURN 'fenced';
END $$;
CREATE FUNCTION membership_cutover.fenced_revoke_digest(t uuid, op bytea, assigned uuid, prior bytea, original_primary bytea)
RETURNS bytea LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE visible_lsn pg_lsn;
BEGIN
    IF current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' OR pg_current_xact_id_if_assigned() IS NOT NULL
        OR membership_cutover.primary_origin() IS DISTINCT FROM original_primary OR NOT EXISTS(SELECT FROM membership_cutover.cancelled_revokes
            WHERE (tenant,operation,claim,prior_digest,origin)=(t,op,assigned,prior,original_primary)
            AND after_digest=membership_cutover.publication_digest(t)) THEN RETURN NULL; END IF;
    visible_lsn:=pg_current_wal_insert_lsn();
    IF pg_current_wal_flush_lsn()<visible_lsn THEN PERFORM pg_logical_emit_message(false,'crm_membership_commit_barrier',''::text,true); END IF;
    IF pg_current_wal_flush_lsn()<visible_lsn THEN RETURN NULL; END IF;
    RETURN membership_cutover.publication_digest(t);
END $$;
REVOKE ALL ON FUNCTION membership_cutover.primary_origin(),membership_cutover.publication_digest(uuid),
    membership_cutover.fence_revoke(uuid,bytea,uuid,bytea,bytea),membership_cutover.fenced_revoke_digest(uuid,bytea,uuid,bytea,bytea) FROM PUBLIC;
REVOKE ALL ON FUNCTION membership_cutover.install_revoke(uuid,uuid,bigint,text,text,bytea,uuid,bytea,timestamptz,bytea),
    membership_cutover.apply_revoke(uuid,uuid,bigint,text,text,bytea,uuid,bytea,timestamptz),
    membership_cutover.revoke_state(uuid,uuid,bigint,text,text,bytea),
    membership_cutover.revoke_observed(uuid,bytea,uuid,bytea) FROM PUBLIC;
COMMIT;
