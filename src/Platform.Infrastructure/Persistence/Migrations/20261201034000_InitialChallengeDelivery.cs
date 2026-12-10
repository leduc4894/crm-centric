using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201034000_InitialChallengeDelivery")]
public sealed class InitialChallengeDelivery : Migration
{
    internal const string PriorActions = "'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','secret.binding.created','secret.binding.activated','secret.binding.pending','secret.binding.reconcile','secret.binding.revoked','secret.binding.recovered','secret.binding.quarantined','installation.approved','installation.staged','installation.publisher_revoked'";

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}},'installation.activated','installation.challenge_restarted'));
        ALTER TABLE integration.installation_challenges ADD COLUMN fence uuid, ADD COLUMN lease_until timestamptz,
            ADD COLUMN prepare_after timestamptz, ADD COLUMN retry_at timestamptz, ADD COLUMN predecessor_operation uuid, ADD COLUMN closed_correlation uuid,
            ADD FOREIGN KEY(tenant_id,installation_id,predecessor_operation)
                REFERENCES integration.installation_challenges(tenant_id,installation_id,operation_id),
            ADD UNIQUE(tenant_id,predecessor_operation);
        CREATE TABLE integration.challenge_remediations(
            tenant_id uuid NOT NULL,installation_id uuid NOT NULL,operation_id uuid NOT NULL,reason text NOT NULL,correlation_id uuid NOT NULL,successor_operation uuid,
            recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),PRIMARY KEY(tenant_id,operation_id),
            FOREIGN KEY(tenant_id,installation_id,operation_id) REFERENCES integration.installation_challenges(tenant_id,installation_id,operation_id),
            FOREIGN KEY(tenant_id,installation_id,successor_operation) REFERENCES integration.installation_challenges(tenant_id,installation_id,operation_id));
        ALTER TABLE integration.challenge_remediations ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.challenge_remediations FORCE ROW LEVEL SECURITY;
        CREATE POLICY remediation_tenant ON integration.challenge_remediations USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);

        {{ChallengeAuthority(false)}}
        CREATE FUNCTION integration.close_challenge(t uuid,op uuid,why text,c uuid) RETURNS text
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            UPDATE integration.installation_challenges SET status='invalidated',lease_until=NULL,retry_at=NULL,closed_correlation=c
                WHERE tenant_id=t AND operation_id=op AND status='pending';
            IF FOUND THEN INSERT INTO integration.challenge_remediations(tenant_id,installation_id,operation_id,reason,correlation_id)
                SELECT t,j.installation_id,op,why,c FROM integration.installation_challenges j WHERE j.tenant_id=t AND j.operation_id=op; END IF;
            RETURN why;
        END $f$;
        CREATE TABLE integration.challenge_attempt_commitments(
            tenant_id uuid NOT NULL,operation_id uuid NOT NULL,attempt integer NOT NULL CHECK(attempt BETWEEN 1 AND 3),
            fence uuid NOT NULL UNIQUE,commitment bytea NOT NULL CHECK(octet_length(commitment)=32),prepared_by name NOT NULL, retry_correlation uuid,
            PRIMARY KEY(tenant_id,operation_id,attempt),FOREIGN KEY(tenant_id,operation_id) REFERENCES integration.installation_challenges);
        ALTER TABLE integration.challenge_attempt_commitments ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.challenge_attempt_commitments FORCE ROW LEVEL SECURITY;
        CREATE POLICY attempt_tenant ON integration.challenge_attempt_commitments USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);

        CREATE FUNCTION integration.challenge_role_separate(preparing boolean) RETURNS boolean
        LANGUAGE plpgsql STABLE SET search_path=pg_catalog AS $f$
        DECLARE opposite regprocedure;
        BEGIN
            opposite:=CASE WHEN preparing THEN 'platform.consume_initial_challenge(uuid,uuid,uuid,bytea,uuid)'::regprocedure
                ELSE 'platform.seal_initial_challenge(uuid,uuid,uuid,uuid,bytea,uuid[],bytea[])'::regprocedure END;
            RETURN NOT EXISTS(SELECT FROM pg_roles r WHERE (r.rolname=session_user OR pg_has_role(session_user,r.oid,'MEMBER')) AND
                (r.rolsuper OR r.rolcreaterole OR r.rolbypassrls OR has_function_privilege(r.oid,opposite,'EXECUTE')
                 OR has_table_privilege(r.oid,'integration.challenge_attempt_commitments','INSERT,UPDATE,DELETE,TRUNCATE,TRIGGER')
                 OR has_any_column_privilege(r.oid,'integration.challenge_attempt_commitments','INSERT,UPDATE')));
        END $f$;
        {{Preparation(false)}}
        CREATE FUNCTION platform.seal_initial_challenge(t uuid,op uuid,ref uuid,cred uuid,mac bytea,fences uuid[],commitments bytea[]) RETURNS text
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF NOT integration.challenge_role_separate(true) THEN RETURN 'CHALLENGE_AUTHORITY_DENIED'; END IF;
            IF cardinality(fences) IS DISTINCT FROM 3 OR cardinality(commitments) IS DISTINCT FROM 3
                OR array_ndims(fences)<>1 OR array_ndims(commitments)<>1 OR array_lower(fences,1)<>1 OR array_lower(commitments,1)<>1
                OR (SELECT count(DISTINCT f) FROM unnest(fences) f)<>3
                OR (SELECT count(DISTINCT k) FROM unnest(commitments) k WHERE octet_length(k)=32)<>3 THEN RETURN 'CHALLENGE_BINDING_INVALID'; END IF;
            IF NOT EXISTS(SELECT FROM platform.initial_challenge_preparation(t,op) e WHERE e.reference=ref AND e.credential_operation=cred AND e.payload_mac=mac)
                THEN RETURN 'CHALLENGE_STALE'; END IF;
            INSERT INTO integration.challenge_attempt_commitments(tenant_id,operation_id,attempt,fence,commitment,prepared_by)
                SELECT t,op,i,fences[i],commitments[i],session_user FROM generate_series(1,3) i;
            RETURN 'CHALLENGE_PREPARED';
        END $f$;
        CREATE FUNCTION platform.reserve_initial_challenge(t uuid,c uuid)
        RETURNS TABLE(operation_id uuid,lease uuid,outcome text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE job integration.installation_challenges; live boolean; moment timestamptz;
        BEGIN
            IF NOT integration.challenge_role_separate(false) THEN RAISE EXCEPTION 'CHALLENGE_AUTHORITY_DENIED' USING ERRCODE='42501'; END IF;
            IF t IS NULL OR c IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RETURN; END IF;
            SELECT j.operation_id INTO operation_id FROM integration.installation_challenges j WHERE j.tenant_id=t AND j.status='pending'
                AND (to_timestamp(j.expires_at)<=clock_timestamp() OR
                    (EXISTS(SELECT FROM integration.challenge_attempt_commitments k WHERE k.tenant_id=t AND k.operation_id=j.operation_id)
                     AND coalesce(j.lease_until,'-infinity')<=clock_timestamp() AND coalesce(j.retry_at,'-infinity')<=clock_timestamp()))
                ORDER BY j.issued_at,j.operation_id LIMIT 1;
            IF NOT FOUND THEN RETURN; END IF;
            live:=integration.lock_challenge_approval(t,operation_id);
            SELECT * INTO job FROM integration.installation_challenges j WHERE j.tenant_id=t AND j.operation_id=reserve_initial_challenge.operation_id;
            moment:=clock_timestamp();
            IF job.status<>'pending' THEN RETURN; END IF;
            IF moment>=to_timestamp(job.expires_at) THEN outcome:=integration.close_challenge(t,operation_id,'CHALLENGE_EXPIRED',c);
            ELSIF job.lease_until>moment OR job.retry_at>moment THEN RETURN;
            ELSIF job.attempts>=3 THEN outcome:=integration.close_challenge(t,operation_id,'CHALLENGE_RETRIES_EXHAUSTED',c);
            ELSIF live IS NOT TRUE OR integration.challenge_key(t,operation_id) IS NULL THEN outcome:=integration.close_challenge(t,operation_id,'CHALLENGE_BINDING_INVALID',c);
            ELSE
                SELECT k.fence INTO STRICT lease FROM integration.challenge_attempt_commitments k WHERE k.tenant_id=t
                    AND k.operation_id=job.operation_id AND k.attempt=job.attempts+1;
                UPDATE integration.installation_challenges j SET attempts=j.attempts+1,fence=lease,
                    lease_until=least(to_timestamp(j.expires_at),moment+interval '20 seconds'),retry_at=NULL
                    WHERE j.tenant_id=t AND j.operation_id=reserve_initial_challenge.operation_id;
                outcome:='CHALLENGE_RESERVED';
            END IF;
            IF lease IS NULL THEN
                UPDATE integration.installation_challenges j SET fence=NULL
                    WHERE j.tenant_id=t AND j.operation_id=reserve_initial_challenge.operation_id;
            END IF;
            RETURN NEXT;
        END $f$;
        CREATE FUNCTION platform.initial_challenge_evidence(t uuid,op uuid,f uuid)
        RETURNS TABLE(installation uuid,challenge uuid,source text,key_id text,origin text,manifest_hash bytea,nonce bytea,
            issued bigint,expires bigint,commitment bytea)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE mac bytea;
        BEGIN
            IF NOT integration.challenge_role_separate(false) OR integration.lock_challenge_approval(t,op) IS NOT TRUE THEN RETURN; END IF;
            mac:=integration.challenge_key(t,op);
            IF mac IS NULL THEN RETURN; END IF;
            RETURN QUERY SELECT j.installation_id,j.challenge_id,j.source,j.key_id,j.origin,j.manifest_hash,j.nonce,
                j.issued_at,j.expires_at,k.commitment FROM integration.installation_challenges j
                JOIN integration.challenge_attempt_commitments k ON (k.tenant_id,k.operation_id,k.attempt,k.fence)=(j.tenant_id,j.operation_id,j.attempts,j.fence)
                WHERE j.tenant_id=t AND j.operation_id=op AND j.status='pending' AND j.fence=f AND j.lease_until>clock_timestamp()
                  AND to_timestamp(j.issued_at)<=clock_timestamp() AND to_timestamp(j.expires_at)>clock_timestamp();
        END $f$;
        {{Activation(false)}}
        CREATE FUNCTION platform.finish_initial_challenge(t uuid,op uuid,f uuid,result text,delay_seconds integer,c uuid) RETURNS text
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF NOT integration.challenge_role_separate(false) THEN RETURN 'CHALLENGE_AUTHORITY_DENIED'; END IF;
            RETURN integration.finish_initial_challenge(t,op,f,result,delay_seconds,NULL,c);
        END $f$;
        CREATE FUNCTION platform.consume_initial_challenge(t uuid,op uuid,f uuid,ticket bytea,c uuid) RETURNS text
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF NOT integration.challenge_role_separate(false) THEN RETURN 'CHALLENGE_AUTHORITY_DENIED'; END IF;
            RETURN integration.finish_initial_challenge(t,op,f,'CHALLENGE_VERIFIED',0,ticket,c);
        END $f$;
        CREATE FUNCTION platform.initial_challenge_result(t uuid,op uuid,f uuid) RETURNS TABLE(reason text,correlation uuid)
        LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT CASE WHEN j.status='consumed' THEN 'INSTALLATION_ACTIVATED' ELSE r.reason END,j.closed_correlation
            FROM integration.installation_challenges j LEFT JOIN integration.challenge_remediations r ON (r.tenant_id,r.operation_id)=(j.tenant_id,j.operation_id)
            WHERE t=nullif(current_setting('crm.tenant_id',true),'')::uuid AND j.tenant_id=t AND j.operation_id=op
                AND (j.fence=f OR (j.fence IS NULL AND j.closed_correlation=f))
                AND j.closed_correlation IS NOT NULL AND (j.status='consumed' OR r.reason IS NOT NULL)
            UNION ALL
            SELECT 'CHALLENGE_RETRY_PENDING',k.retry_correlation FROM integration.challenge_attempt_commitments k
                WHERE t=nullif(current_setting('crm.tenant_id',true),'')::uuid AND k.tenant_id=t AND k.operation_id=op
                  AND k.fence=f AND k.retry_correlation IS NOT NULL
        $f$;
        {{Restart(false)}}
        REVOKE ALL ON FUNCTION integration.challenge_role_separate(boolean),integration.finish_initial_challenge(uuid,uuid,uuid,text,integer,bytea,uuid),platform.initial_challenge_preparation(uuid,uuid),platform.seal_initial_challenge(uuid,uuid,uuid,uuid,bytea,uuid[],bytea[]),platform.consume_initial_challenge(uuid,uuid,uuid,bytea,uuid),
            integration.lock_challenge_approval(uuid,uuid),integration.challenge_key(uuid,uuid),
            integration.close_challenge(uuid,uuid,text,uuid),platform.reserve_initial_challenge(uuid,uuid),
            platform.initial_challenge_evidence(uuid,uuid,uuid),platform.finish_initial_challenge(uuid,uuid,uuid,text,integer,uuid),
            platform.initial_challenge_result(uuid,uuid,uuid),platform.restart_initial_challenge(uuid,uuid,uuid,uuid,bytea,uuid) FROM PUBLIC;
        """);

    internal static string ChallengeAuthority(bool rotation) => $$"""
        CREATE OR REPLACE FUNCTION integration.lock_challenge_approval(t uuid,op uuid) RETURNS boolean
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE initial integration.installation_challenges; pinned boolean; current_row integration.installations;
        BEGIN
            IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RETURN false; END IF;
            SELECT * INTO initial FROM integration.installation_challenges WHERE tenant_id=t AND operation_id=op;
            IF NOT FOUND THEN RETURN false; END IF;
            SELECT NOT a.revoked AND a.revision=initial.anchor_revision AND a.fingerprint=initial.fingerprint
                AND initial.origin=ANY(a.allowed_origins) INTO pinned FROM integration.publisher_anchors a
                WHERE a.module_id=initial.module_id AND a.key_id=initial.signing_key FOR UPDATE;
            SELECT * INTO current_row FROM integration.installations WHERE tenant_id=t AND id=initial.installation_id FOR UPDATE;
            PERFORM FROM integration.installation_challenges WHERE tenant_id=t AND operation_id=op FOR UPDATE;
            RETURN pinned IS TRUE AND ((current_row.state='pending_approval' AND current_row.active_proof_operation IS NULL
                {{(rotation ? "AND initial.rotation_parent IS NULL) OR (current_row.state IN ('active','degraded') AND current_row.active_proof_operation=initial.rotation_parent" : "")}}))
                AND current_row.revision=initial.approval_revision AND current_row.candidate_hash=initial.manifest_hash
                AND current_row.approved_hash=initial.manifest_hash AND current_row.granted_scopes=initial.granted_scopes
                AND initial.source='/modules/'||initial.module_id||'/installations/'||initial.installation_id
                AND EXISTS(SELECT FROM integration.install_requests r JOIN integration.discovery_work w
                  ON (w.tenant_id,w.installation_id)=(r.tenant_id,r.installation_id)
                  JOIN integration.manifest_proofs p ON (p.tenant_id,p.installation_id,p.manifest_hash)=(r.tenant_id,r.installation_id,initial.manifest_hash)
                  WHERE r.tenant_id=t AND r.installation_id=initial.installation_id AND r.manifest_url=initial.manifest_url
                    AND w.status='completed' AND w.verified_origin=initial.origin AND w.anchor_revision=initial.anchor_revision
                    AND p.module_id=initial.module_id AND p.key_id=initial.signing_key AND p.key_fingerprint=initial.fingerprint
                    AND p.manifest_source=r.manifest_url AND p.actor_issuer=r.actor_issuer AND p.actor_subject=r.actor_subject);
        END $f$;
        CREATE OR REPLACE FUNCTION integration.challenge_key(t uuid,op uuid) RETURNS bytea
        LANGUAGE sql VOLATILE SET search_path=pg_catalog AS $f$
            SELECT b.payload_mac FROM integration.installation_challenges c JOIN integration.credential_bindings b
                ON (b.tenant_id,b.installation_id,b.reference_id,b.operation_id,b.key_id)
                   =(c.tenant_id,c.installation_id,c.credential_reference,c.credential_operation,c.key_id)
                WHERE c.tenant_id=t AND c.operation_id=op AND b.direction='inbound' AND b.status='proof_ready'
                {{(rotation ? "AND ((c.rotation_parent IS NULL AND b.predecessor IS NULL) OR integration.rotation_predecessor_live(t,c.installation_id,c.rotation_parent,b.predecessor))" : "AND b.predecessor IS NULL")}} AND b.proof_storage_version=1 AND b.proof_confirmation_id IS NOT NULL
                AND b.revoked_at IS NULL AND (b.expires_at IS NULL OR b.expires_at>clock_timestamp()) FOR UPDATE OF b
        $f$;
        """;

    internal static string Preparation(bool rotation) => $$"""
        CREATE OR REPLACE FUNCTION platform.initial_challenge_preparation(t uuid,target uuid)
        RETURNS TABLE(operation_id uuid,installation uuid,challenge uuid,source text,key_id text,origin text,manifest_hash bytea,nonce bytea,
            issued bigint,expires bigint,reference uuid,credential_operation uuid,payload_mac bytea)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE op uuid; mac bytea; live boolean;
        BEGIN
            IF NOT integration.challenge_role_separate(true) THEN RAISE EXCEPTION 'CHALLENGE_AUTHORITY_DENIED' USING ERRCODE='42501'; END IF;
            IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RETURN; END IF;
            SELECT j.operation_id INTO op FROM integration.installation_challenges j
                JOIN integration.installations x ON (x.tenant_id,x.id,x.revision)=(j.tenant_id,j.installation_id,j.approval_revision)
                JOIN integration.publisher_anchors a ON (a.module_id,a.key_id,a.revision,a.fingerprint)=(j.module_id,j.signing_key,j.anchor_revision,j.fingerprint)
                JOIN integration.credential_bindings b ON (b.tenant_id,b.reference_id,b.operation_id)=(j.tenant_id,j.credential_reference,j.credential_operation)
                WHERE j.tenant_id=t AND (target IS NULL OR j.operation_id=target) AND j.status='pending' AND {{(rotation ? "((x.state='pending_approval' AND j.rotation_parent IS NULL) OR (x.state IN ('active','degraded') AND x.active_proof_operation=j.rotation_parent))" : "x.state='pending_approval'")}}
                  AND x.candidate_hash=j.manifest_hash AND x.approved_hash=j.manifest_hash AND x.granted_scopes=j.granted_scopes
                  AND (target IS NOT NULL OR j.prepare_after IS NULL OR j.prepare_after<=clock_timestamp())
                  AND NOT a.revoked AND b.status='proof_ready' AND b.revoked_at IS NULL AND (b.expires_at IS NULL OR b.expires_at>clock_timestamp())
                  AND b.direction='inbound' {{(rotation ? "AND ((j.rotation_parent IS NULL)=(b.predecessor IS NULL))" : "AND b.predecessor IS NULL")}} AND b.proof_storage_version=1 AND b.proof_confirmation_id IS NOT NULL
                  AND (b.installation_id,b.key_id)=(j.installation_id,j.key_id) AND j.attempts=0 AND to_timestamp(j.expires_at)>clock_timestamp()
                  AND NOT EXISTS(SELECT FROM integration.challenge_attempt_commitments k WHERE k.tenant_id=t AND k.operation_id=j.operation_id)
                ORDER BY coalesce(j.prepare_after,to_timestamp(j.issued_at)),j.issued_at,j.operation_id LIMIT 1;
            IF NOT FOUND THEN RETURN; END IF;
            live:=integration.lock_challenge_approval(t,op);
            IF target IS NULL THEN
                UPDATE integration.installation_challenges j
                    SET prepare_after=least(to_timestamp(j.expires_at),clock_timestamp()+interval '10 seconds')
                    WHERE j.tenant_id=t AND j.operation_id=op AND j.status='pending' AND j.attempts=0
                        AND to_timestamp(j.expires_at)>clock_timestamp() AND (j.prepare_after IS NULL OR j.prepare_after<=clock_timestamp())
                        AND NOT EXISTS(SELECT FROM integration.challenge_attempt_commitments k WHERE k.tenant_id=t AND k.operation_id=op);
                IF NOT FOUND THEN RETURN; END IF;
            END IF;
            IF live IS NOT TRUE THEN RETURN; END IF;
            mac:=integration.challenge_key(t,op);
            IF mac IS NULL THEN RETURN; END IF;
            RETURN QUERY SELECT j.operation_id,j.installation_id,j.challenge_id,j.source,j.key_id,j.origin,j.manifest_hash,j.nonce,
                j.issued_at,j.expires_at,j.credential_reference,j.credential_operation,mac FROM integration.installation_challenges j
                WHERE j.tenant_id=t AND j.operation_id=op AND j.status='pending' AND j.attempts=0 AND to_timestamp(j.expires_at)>clock_timestamp()
                  AND NOT EXISTS(SELECT FROM integration.challenge_attempt_commitments k WHERE k.tenant_id=t AND k.operation_id=op);
        END $f$;
        """;

    internal static string Activation(bool rotation) => $$"""
        CREATE OR REPLACE FUNCTION integration.require_installation_proof() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            IF EXISTS(SELECT FROM integration.install_requests WHERE tenant_id=NEW.tenant_id AND installation_id=NEW.installation_id)
                AND NOT (TG_OP='UPDATE' AND OLD.status='proof_ready' AND EXISTS(SELECT FROM integration.installations x
                    JOIN integration.installation_challenges j ON (j.tenant_id,j.installation_id,j.operation_id)=(x.tenant_id,x.id,x.active_proof_operation)
                    WHERE x.tenant_id=NEW.tenant_id AND x.id=NEW.installation_id AND {{(rotation ? "x.state IN ('active','degraded')" : "x.state='active'")}}
                    AND j.status='consumed' AND j.credential_reference=NEW.reference_id AND j.credential_operation=NEW.operation_id
                    AND j.key_id=NEW.key_id AND j.approval_revision+1=x.revision AND x.approved_hash=j.manifest_hash))
                THEN RAISE EXCEPTION 'INSTALLATION_PROOF_REQUIRED' USING ERRCODE='23514'; END IF;
            RETURN NEW;
        END $f$;
        CREATE OR REPLACE FUNCTION integration.finish_initial_challenge(t uuid,op uuid,f uuid,result text,delay_seconds integer,ticket bytea,c uuid) RETURNS text
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE live boolean; job integration.installation_challenges; moment timestamptz; expected bytea; supplied bytea; difference integer:=0;
        BEGIN
            IF t IS NULL OR c IS NULL OR f IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RETURN 'CHALLENGE_STALE'; END IF;
            live:=integration.lock_challenge_approval(t,op);
            SELECT * INTO job FROM integration.installation_challenges WHERE tenant_id=t AND operation_id=op;
            IF NOT FOUND OR job.fence IS DISTINCT FROM f THEN RETURN 'CHALLENGE_STALE'; END IF;
            IF job.status='consumed' THEN RETURN 'INSTALLATION_ACTIVATED'; END IF;
            IF job.status<>'pending' THEN RETURN coalesce((SELECT reason FROM integration.challenge_remediations
                WHERE tenant_id=t AND operation_id=op),'CHALLENGE_STALE'); END IF;
            IF live IS NOT TRUE OR integration.challenge_key(t,op) IS NULL THEN RETURN integration.close_challenge(t,op,'CHALLENGE_BINDING_INVALID',c); END IF;
            moment:=clock_timestamp();
            IF moment>=to_timestamp(job.expires_at) THEN RETURN integration.close_challenge(t,op,'CHALLENGE_EXPIRED',c); END IF;
            IF job.lease_until IS NULL OR job.lease_until<=moment THEN RETURN 'CHALLENGE_STALE'; END IF;
            IF result='CHALLENGE_RETRY_PENDING' THEN
                IF job.attempts>=3 THEN RETURN integration.close_challenge(t,op,'CHALLENGE_RETRIES_EXHAUSTED',c); END IF;
                UPDATE integration.installation_challenges SET lease_until=NULL,fence=NULL,
                    retry_at=least(to_timestamp(job.expires_at),moment+make_interval(secs=>greatest(0,least(coalesce(delay_seconds,1),300))))
                    WHERE tenant_id=t AND operation_id=op;
                UPDATE integration.challenge_attempt_commitments SET retry_correlation=c
                    WHERE tenant_id=t AND operation_id=op AND fence=f;
                RETURN result;
            ELSIF result IN ('CHALLENGE_RESPONSE_INVALID','CHALLENGE_PROOF_INVALID','CHALLENGE_ENDPOINT_REJECTED','CHALLENGE_BINDING_INVALID',
                'CHALLENGE_EXPIRED','ENDPOINT_ADDRESS_DENIED','INSTALLATION_TLS_CERTIFICATE_INVALID','CHALLENGE_KEY_UNAVAILABLE') THEN
                RETURN integration.close_challenge(t,op,result,c);
            ELSIF result IS DISTINCT FROM 'CHALLENGE_VERIFIED' OR to_timestamp(job.issued_at)>moment THEN RETURN 'CHALLENGE_STALE'; END IF;
            IF ticket IS NULL OR octet_length(ticket)<>32 THEN RETURN 'CHALLENGE_STALE'; END IF;
            SELECT k.commitment INTO expected FROM integration.challenge_attempt_commitments k WHERE k.tenant_id=t AND k.operation_id=op
                AND k.attempt=job.attempts AND k.fence=f AND k.prepared_by<>session_user;
            IF NOT FOUND THEN RETURN 'CHALLENGE_AUTHORITY_DENIED'; END IF;
            supplied:=sha256(ticket);
            FOR i IN 0..31 LOOP difference:=difference | (get_byte(supplied,i) # get_byte(expected,i)); END LOOP;
            IF difference<>0 THEN RETURN integration.close_challenge(t,op,'CHALLENGE_PROOF_INVALID',c); END IF;
            UPDATE integration.installation_challenges SET status='consumed',lease_until=NULL,retry_at=NULL,closed_correlation=c WHERE tenant_id=t AND operation_id=op;
            UPDATE integration.installations SET state={{(rotation ? "CASE WHEN job.rotation_parent IS NULL THEN 'active' ELSE state END" : "'active'")}},revision=revision+1,active_proof_operation=op
                WHERE tenant_id=t AND id=job.installation_id AND revision=job.approval_revision;
            IF NOT FOUND THEN RAISE EXCEPTION 'CHALLENGE_STALE'; END IF;
            UPDATE integration.credential_bindings SET status='active',lease_id=NULL,lease_until=NULL
                WHERE tenant_id=t AND installation_id=job.installation_id AND reference_id=job.credential_reference AND status='proof_ready';
            IF NOT FOUND THEN RAISE EXCEPTION 'CHALLENGE_STALE'; END IF;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,'postgres',session_user,'installation.activated',job.installation_id,
                    jsonb_build_object('operationId',op,'revision',job.approval_revision+1)::text,c::text);
            RETURN 'INSTALLATION_ACTIVATED';
        END $f$;
        """;

    internal static string Restart(bool rotation) => $$"""
        CREATE OR REPLACE FUNCTION platform.restart_initial_challenge(t uuid,failed uuid,ref uuid,cred_op uuid,n bytea,c uuid)
        RETURNS TABLE(operation_id uuid,outcome text) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE prior integration.installation_challenges; binding integration.credential_bindings; live boolean; issued bigint;
        BEGIN
            IF t IS NULL OR c IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RETURN; END IF;
            live:=integration.lock_challenge_approval(t,failed);
            SELECT j.operation_id INTO operation_id FROM integration.installation_challenges j WHERE j.tenant_id=t AND j.predecessor_operation=failed;
            IF FOUND THEN outcome:='CHALLENGE_RESTARTED'; RETURN NEXT; RETURN; END IF;
            SELECT * INTO prior FROM integration.installation_challenges j WHERE j.tenant_id=t AND j.operation_id=failed;
            IF NOT FOUND {{(rotation ? "OR prior.rotation_parent IS NOT NULL" : "")}} OR live IS NOT TRUE OR prior.status<>'invalidated' OR ref IS NULL OR ref=prior.credential_reference
                OR octet_length(n) IS DISTINCT FROM 32 OR n=prior.nonce THEN outcome:='CHALLENGE_RESTART_INELIGIBLE'; RETURN NEXT; RETURN; END IF;
            SELECT b.* INTO binding FROM integration.credential_bindings b JOIN integration.challenge_remediations r
                ON r.tenant_id=b.tenant_id AND r.operation_id=failed WHERE b.tenant_id=t AND b.installation_id=prior.installation_id
                AND b.reference_id=ref AND b.operation_id=cred_op AND b.direction='inbound' AND b.status='proof_ready' AND b.predecessor IS NULL
                AND b.proof_storage_version=1 AND b.proof_confirmed_at>=r.recorded_at AND b.revoked_at IS NULL
                AND (b.expires_at IS NULL OR b.expires_at>clock_timestamp())
                AND NOT EXISTS(SELECT FROM integration.installation_challenges j WHERE j.tenant_id=t AND j.credential_reference=b.reference_id)
                FOR UPDATE OF b;
            IF NOT FOUND THEN outcome:='CHALLENGE_RESTART_INELIGIBLE'; RETURN NEXT; RETURN; END IF;
            UPDATE integration.credential_bindings SET status='revoked',lease_id=NULL,lease_until=NULL WHERE tenant_id=t
                AND installation_id=prior.installation_id AND reference_id=prior.credential_reference AND status<>'revoked';
            UPDATE integration.installations SET revision=revision+1 WHERE tenant_id=t AND id=prior.installation_id AND revision=prior.approval_revision;
            IF NOT FOUND THEN RAISE EXCEPTION 'CHALLENGE_STALE'; END IF;
            issued:=floor(extract(epoch FROM clock_timestamp()))::bigint;
            INSERT INTO integration.installation_challenges AS j(tenant_id,installation_id,approval_revision,module_id,signing_key,anchor_revision,
                fingerprint,origin,manifest_url,manifest_hash,granted_scopes,source,credential_reference,credential_operation,key_id,nonce,
                issued_at,expires_at,correlation_id,predecessor_operation) VALUES(t,prior.installation_id,prior.approval_revision+1,prior.module_id,prior.signing_key,
                prior.anchor_revision,prior.fingerprint,prior.origin,prior.manifest_url,prior.manifest_hash,prior.granted_scopes,prior.source,
                binding.reference_id,binding.operation_id,binding.key_id,n,issued,issued+300,c,failed) RETURNING j.operation_id INTO operation_id;
            UPDATE integration.challenge_remediations r SET successor_operation=restart_initial_challenge.operation_id
                WHERE r.tenant_id=t AND r.operation_id=failed;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,'postgres',session_user,'installation.challenge_restarted',prior.installation_id,
                    jsonb_build_object('operationId',operation_id,'predecessor',failed)::text,c::text);
            outcome:='CHALLENGE_RESTARTED'; RETURN NEXT;
        END $f$;
        """;

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        LOCK TABLE integration.installation_challenges IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.installation_challenges NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.installation_challenges) THEN RAISE EXCEPTION 'retain challenge history; use a forward fix'; END IF; END $f$;
        ALTER TABLE integration.installation_challenges FORCE ROW LEVEL SECURITY;
        DROP FUNCTION integration.challenge_role_separate(boolean),integration.finish_initial_challenge(uuid,uuid,uuid,text,integer,bytea,uuid),platform.initial_challenge_preparation(uuid,uuid),platform.seal_initial_challenge(uuid,uuid,uuid,uuid,bytea,uuid[],bytea[]),platform.consume_initial_challenge(uuid,uuid,uuid,bytea,uuid),
            integration.lock_challenge_approval(uuid,uuid),integration.challenge_key(uuid,uuid),
            integration.close_challenge(uuid,uuid,text,uuid),platform.reserve_initial_challenge(uuid,uuid),
            platform.initial_challenge_evidence(uuid,uuid,uuid),platform.finish_initial_challenge(uuid,uuid,uuid,text,integer,uuid),
            platform.initial_challenge_result(uuid,uuid,uuid),platform.restart_initial_challenge(uuid,uuid,uuid,uuid,bytea,uuid);
        CREATE OR REPLACE FUNCTION integration.require_installation_proof() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            IF EXISTS(SELECT FROM integration.install_requests WHERE tenant_id=NEW.tenant_id AND installation_id=NEW.installation_id)
                THEN RAISE EXCEPTION 'INSTALLATION_PROOF_REQUIRED' USING ERRCODE='23514'; END IF;
            RETURN NEW;
        END $f$;
        DROP TABLE integration.challenge_attempt_commitments,integration.challenge_remediations;
        ALTER TABLE integration.installation_challenges DROP COLUMN closed_correlation,DROP COLUMN predecessor_operation,DROP COLUMN prepare_after,DROP COLUMN retry_at,DROP COLUMN lease_until,DROP COLUMN fence;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}}));
        """);
}
