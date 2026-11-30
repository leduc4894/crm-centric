BEGIN;
CREATE TABLE membership_cutover.revoke_receipts (
    tenant uuid NOT NULL, operation bytea NOT NULL CHECK(octet_length(operation)=32),
    claim uuid NOT NULL UNIQUE, target uuid NOT NULL, prior_version bigint NOT NULL,
    actor_issuer text NOT NULL, actor_subject text NOT NULL, prior_digest bytea NOT NULL,
    after_digest bytea, PRIMARY KEY(tenant,operation)
);
CREATE TABLE membership_cutover.revoke_in_progress (
    xid xid8 PRIMARY KEY, tenant uuid NOT NULL, target uuid NOT NULL, prior_version bigint NOT NULL
);

CREATE TABLE membership_cutover.revoke_permits (
    claim uuid PRIMARY KEY, tenant uuid NOT NULL, target uuid NOT NULL, prior_version bigint NOT NULL,
    issuer text NOT NULL, subject text NOT NULL, operation bytea NOT NULL CHECK(octet_length(operation)=32),
    prior_digest bytea NOT NULL CHECK(octet_length(prior_digest)=32), expires timestamptz NOT NULL,
    UNIQUE(tenant,operation)
);
CREATE FUNCTION membership_cutover.install_revoke(t uuid, target_id uuid, expected bigint, iss text, subject_id text,
    op bytea, claim_id uuid, before_hash bytea, valid_until timestamptz) RETURNS void
LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
    IF valid_until<=clock_timestamp() OR valid_until>clock_timestamp()+interval '60 seconds'
       OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
       THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_PERMIT_INVALID'; END IF;
    PERFORM set_config('synchronous_commit','on',true);
    INSERT INTO membership_cutover.revoke_permits VALUES(claim_id,t,target_id,expected,iss,subject_id,op,before_hash,valid_until);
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
    PERFORM set_config('crm.tenant_id',t::text,true);
    IF valid_until <= clock_timestamp() OR valid_until > clock_timestamp()+interval '60 seconds'
       OR membership_cutover.digest(t) IS DISTINCT FROM before_hash OR octet_length(before_hash)<>32
       OR NOT platform.lock_active_membership(iss,subject_id,t) OR NOT platform.lock_verified_staff(iss,subject_id)
       OR NOT EXISTS (SELECT FROM platform.memberships m WHERE m.tenant_id=t AND m.id=target_id
            AND (m.issuer,m.subject)<>(iss,subject_id) AND m.status='active' AND m.role<>'owner' AND m.version=expected)
       THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_DENIED'; END IF;
    DELETE FROM membership_cutover.revoke_permits WHERE (claim,tenant,target,prior_version,issuer,subject,operation,prior_digest,expires)=
        (claim_id,t,target_id,expected,iss,subject_id,op,before_hash,valid_until);
    IF NOT FOUND THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_PERMIT_INVALID'; END IF;
    INSERT INTO membership_cutover.revoke_receipts VALUES (t,op,claim_id,target_id,expected,iss,subject_id,before_hash,NULL);
    INSERT INTO membership_cutover.revoke_in_progress VALUES(pg_current_xact_id(),t,target_id,expected);
    SELECT result.outcome INTO outcome FROM platform.update_membership(t,target_id,expected,NULL,'inactive',iss,subject_id,claim_id::text) result;
    IF outcome IS DISTINCT FROM 'updated' THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_DENIED'; END IF;
    DELETE FROM membership_cutover.revoke_in_progress WHERE xid=pg_current_xact_id();
    after_hash:=membership_cutover.digest(t);
    IF after_hash IS NULL OR after_hash=before_hash OR clock_timestamp()>=valid_until THEN RAISE EXCEPTION 'MEMBERSHIP_REVOKE_UNVERIFIED'; END IF;
    UPDATE membership_cutover.revoke_receipts SET after_digest=after_hash WHERE tenant=t AND operation=op;
END $$;

CREATE FUNCTION membership_cutover.revoke_state(t uuid, target_id uuid, expected bigint, iss text, subject_id text, op bytea)
RETURNS TABLE(digest bytea, eligible boolean, claim uuid, prior_digest bytea, after_digest bytea)
LANGUAGE sql STABLE STRICT SECURITY DEFINER SET search_path=pg_catalog SET row_security=off AS $$
    SELECT membership_cutover.digest(t),
        EXISTS(SELECT FROM platform.memberships m WHERE m.tenant_id=t AND m.id=target_id AND m.role<>'owner'
               AND m.status='active' AND m.version=expected AND (m.issuer,m.subject)<>(iss,subject_id)),
        r.claim,r.prior_digest,r.after_digest
    FROM platform.tenants tenant
    LEFT JOIN membership_cutover.revoke_receipts r ON r.tenant=t AND r.operation=op
        AND (r.target,r.prior_version,r.actor_issuer,r.actor_subject)=(target_id,expected,iss,subject_id)
    WHERE tenant.id=t AND tenant.status='active' AND EXISTS(SELECT FROM platform.memberships m
        WHERE (m.tenant_id,m.issuer,m.subject)=(t,iss,subject_id) AND m.status='active' AND m.role IN ('admin','owner'))
        AND EXISTS(SELECT FROM platform.staff_bindings s WHERE (s.issuer,s.subject)=(iss,subject_id) AND s.status='active')
$$;
CREATE FUNCTION membership_cutover.revoke_observed(t uuid, op bytea, assigned uuid, result bytea)
RETURNS boolean LANGUAGE plpgsql STRICT SECURITY DEFINER SET search_path=pg_catalog SET row_security=off AS $$
DECLARE position pg_lsn;
BEGIN
    IF current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' OR pg_is_in_recovery()
       OR pg_current_xact_id_if_assigned() IS NOT NULL OR membership_cutover.digest(t) IS DISTINCT FROM result
       OR NOT EXISTS(SELECT FROM membership_cutover.revoke_receipts WHERE
            (tenant,operation,claim,after_digest)=(t,op,assigned,result)) THEN RETURN false; END IF;
    position:=pg_current_wal_insert_lsn();
    IF pg_current_wal_flush_lsn()<position THEN
        PERFORM pg_logical_emit_message(false,'crm_membership_commit_barrier',''::text,true);
    END IF;
    RETURN pg_current_wal_flush_lsn()>=position;
END $$;
REVOKE ALL ON FUNCTION membership_cutover.install_revoke(uuid,uuid,bigint,text,text,bytea,uuid,bytea,timestamptz),
    membership_cutover.apply_revoke(uuid,uuid,bigint,text,text,bytea,uuid,bytea,timestamptz),
    membership_cutover.revoke_state(uuid,uuid,bigint,text,text,bytea),
    membership_cutover.revoke_observed(uuid,bytea,uuid,bytea) FROM PUBLIC;
COMMIT;
