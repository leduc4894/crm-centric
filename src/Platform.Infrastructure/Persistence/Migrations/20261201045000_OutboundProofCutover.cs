using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201045000_OutboundProofCutover")]
public sealed class OutboundProofCutover : Migration
{
    protected override void Up(MigrationBuilder migrations)
    {
        migrations.Sql("""
        CREATE TABLE integration.outbound_verifiers (
            login_oid oid NOT NULL, login_name name NOT NULL, tenant_id uuid NOT NULL, installation_id uuid NOT NULL,
            purpose text NOT NULL CHECK(purpose IN ('panel','action')), PRIMARY KEY(login_oid,tenant_id,installation_id,purpose),
            FOREIGN KEY(tenant_id,installation_id) REFERENCES integration.installations(tenant_id,id)
        );
        CREATE TABLE integration.outbound_proofs (
            tenant_id uuid NOT NULL, installation_id uuid NOT NULL, registration_id uuid NOT NULL REFERENCES integration.outbound_registrations(id),
            fence uuid PRIMARY KEY, nonce bytea NOT NULL CHECK(octet_length(nonce)=32),
            issued_at timestamptz NOT NULL, expires_at timestamptz NOT NULL, installation_revision bigint NOT NULL,
            reference_id uuid NOT NULL REFERENCES integration.credential_bindings(reference_id),
            receipt_digest bytea CHECK(octet_length(receipt_digest)=32), verified_by name, correlation_id uuid NOT NULL,
            verified_at timestamptz, retirement_requested_at timestamptz, retired_registration_id uuid REFERENCES integration.outbound_registrations(id),
            CHECK ((receipt_digest IS NULL)=(verified_at IS NULL) AND (verified_by IS NULL)=(verified_at IS NULL))
        );
        CREATE INDEX outbound_proof_history ON integration.outbound_proofs(tenant_id,installation_id,registration_id,issued_at DESC);
        CREATE UNIQUE INDEX outbound_proof_consumed ON integration.outbound_proofs(registration_id) WHERE verified_at IS NOT NULL;
        ALTER TABLE integration.outbound_verifiers ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.outbound_verifiers FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.outbound_proofs ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.outbound_proofs FORCE ROW LEVEL SECURITY;
        CREATE POLICY outbound_verifier_tenant ON integration.outbound_verifiers USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        CREATE POLICY outbound_proof_tenant ON integration.outbound_proofs USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.outbound_verifiers,integration.outbound_proofs FROM PUBLIC;

        CREATE FUNCTION integration.lock_outbound_enrollment() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            PERFORM pg_advisory_xact_lock(hashtextextended(NEW.tenant_id::text||NEW.installation_id::text||NEW.purpose, 1));
            RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION integration.lock_outbound_enrollment() FROM PUBLIC;
        CREATE TRIGGER outbound_enrollment_serialization BEFORE INSERT ON integration.outbound_registrations
            FOR EACH ROW EXECUTE FUNCTION integration.lock_outbound_enrollment();

        CREATE FUNCTION integration.outbound_verifier_authorized(t uuid,i uuid,p text) RETURNS boolean
        LANGUAGE sql VOLATILE SET search_path=pg_catalog AS $f$
            SELECT EXISTS(SELECT FROM integration.outbound_verifiers v JOIN pg_roles r ON (r.oid,r.rolname)=(v.login_oid,v.login_name)
              WHERE (v.tenant_id,v.installation_id,v.purpose)=(t,i,p) AND r.rolname=session_user AND r.rolcanlogin
              AND NOT(r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolbypassrls OR r.rolreplication)
              AND NOT EXISTS(SELECT FROM pg_auth_members m WHERE r.oid IN(m.member,m.roleid))
              AND NOT EXISTS(SELECT FROM pg_proc other WHERE other.pronamespace='platform'::regnamespace AND
                ((other.proname NOT IN('outbound_proof_attempt','finish_outbound_proof','outbound_proof_result') AND has_function_privilege(r.oid,other.oid,'EXECUTE'))
                OR has_function_privilege(r.oid,other.oid,'EXECUTE WITH GRANT OPTION'))) FOR SHARE OF v);
        $f$;
        CREATE FUNCTION integration.outbound_grants_match(required text[],p text,manifest bytea,granted text[]) RETURNS boolean
        LANGUAGE sql IMMUTABLE STRICT SET search_path=pg_catalog AS $f$
            SELECT required <@ granted AND required <@ ARRAY(SELECT DISTINCT sc FROM
                jsonb_array_elements(convert_from(manifest,'UTF8')::jsonb->(CASE p WHEN 'panel' THEN 'panels' ELSE 'actions' END)) descs(d)
                CROSS JOIN LATERAL jsonb_array_elements_text(d->'requiredScopes') scopes(sc)
                WHERE NOT EXISTS(SELECT FROM jsonb_array_elements_text(d->'requiredScopes') required(q)
                    WHERE NOT(q=ANY(granted))));
        $f$;
        REVOKE ALL ON FUNCTION integration.outbound_grants_match(text[],text,bytea,text[]) FROM PUBLIC;
        """);
        migrations.Sql(Eligible(false));
        migrations.Sql("""
        REVOKE ALL ON FUNCTION integration.outbound_binding_eligible(uuid,uuid,uuid) FROM PUBLIC;
        CREATE FUNCTION integration.outbound_candidate(t uuid,i uuid,op uuid)
        RETURNS TABLE(reference_id uuid,payload_mac bytea,installation_revision bigint,issuer_url text,receiver_origin text,prior_registration uuid)
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE p text;
        BEGIN
            SELECT r.purpose INTO p FROM integration.outbound_registrations r WHERE (r.tenant_id,r.installation_id,r.id)=(t,i,op);
            IF NOT FOUND OR NOT integration.outbound_verifier_authorized(t,i,p) THEN RETURN; END IF;
            IF NOT integration.live_installation_authority(t,i) THEN RETURN; END IF;
            PERFORM pg_advisory_xact_lock(hashtextextended(t::text||i::text||p,1));
            RETURN QUERY SELECT b.reference_id,b.payload_mac,x.revision,iss.issuer,j.origin,prior.id
            FROM integration.outbound_registrations r
            JOIN integration.outbound_issuers iss ON iss.id=r.issuer_id AND iss.enabled
            JOIN integration.installations x ON (x.tenant_id,x.id)=(r.tenant_id,r.installation_id)
            JOIN integration.installation_challenges j ON (j.tenant_id,j.installation_id,j.operation_id)=(x.tenant_id,x.id,x.active_proof_operation)
            JOIN integration.manifest_snapshots s ON (s.tenant_id,s.installation_id,s.manifest_hash)=(x.tenant_id,x.id,x.approved_hash)
            JOIN integration.credential_bindings b ON (b.tenant_id,b.installation_id,b.operation_id)=(r.tenant_id,r.installation_id,r.id)
            LEFT JOIN LATERAL (
                SELECT old.id,ob.reference_id FROM integration.outbound_registrations old JOIN integration.outbound_proofs proof
                ON (proof.tenant_id,proof.installation_id,proof.registration_id)=(old.tenant_id,old.installation_id,old.id)
                JOIN integration.credential_bindings ob ON ob.reference_id=proof.reference_id
                WHERE (old.tenant_id,old.installation_id,old.purpose)=(t,i,p) AND proof.verified_at IS NOT NULL
                    AND ob.status='active' AND ob.revoked_at IS NULL AND ob.expires_at IS NULL FOR SHARE OF ob
            ) prior ON true
            WHERE (r.tenant_id,r.installation_id,r.id)=(t,i,op) AND NOT r.disabled AND b.direction='outbound'
              AND b.status IN('pending','reconcile') AND b.revoked_at IS NULL AND b.predecessor IS NOT DISTINCT FROM prior.reference_id
              AND (b.lease_until IS NULL OR b.lease_until<=clock_timestamp())
              AND NOT EXISTS(SELECT FROM integration.outbound_registrations newer WHERE
                (newer.tenant_id,newer.installation_id,newer.purpose)=(t,i,p) AND newer.revision>r.revision)
              AND integration.outbound_grants_match(r.scopes,r.purpose,s.manifest,x.granted_scopes)
              FOR SHARE OF iss,r FOR UPDATE OF b;
        END $f$;
        REVOKE ALL ON FUNCTION integration.outbound_verifier_authorized(uuid,uuid,text),integration.outbound_candidate(uuid,uuid,uuid) FROM PUBLIC;

        """);
        migrations.Sql(Stage(false));
        migrations.Sql("""
        REVOKE ALL ON FUNCTION platform.operator_outbound_intent(uuid,uuid,uuid,bytea,uuid) FROM PUBLIC;
        CREATE FUNCTION platform.outbound_proof_attempt(t uuid,i uuid,op uuid,c uuid)
        RETURNS TABLE(fence uuid,nonce bytea,expires bigint,reference_id uuid,payload_mac bytea,revision bigint,purpose text,
            issuer text,client_id text,audience text,scopes text[],origin text,receiver_key bytea)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE candidate record; moment timestamptz; first_at timestamptz; n integer; deadline timestamptz;
        BEGIN
            IF t IS NULL OR c IS NULL THEN RETURN; END IF;
            PERFORM set_config('crm.tenant_id',t::text,true);
            SELECT * INTO candidate FROM integration.outbound_candidate(t,i,op);
            IF NOT FOUND THEN RETURN; END IF;
            moment:=clock_timestamp();
            SELECT count(*),min(pr.issued_at) INTO n,first_at FROM integration.outbound_proofs pr
                WHERE (pr.tenant_id,pr.installation_id,pr.registration_id)=(t,i,op);
            deadline:=least(moment+interval '30 seconds',coalesce(first_at,moment)+interval '5 minutes');
            IF n>=3 OR deadline<=moment OR EXISTS(SELECT FROM integration.outbound_proofs pr
                WHERE (pr.tenant_id,pr.installation_id,pr.registration_id)=(t,i,op)
                AND (pr.expires_at>moment OR pr.verified_at IS NOT NULL)) THEN RETURN; END IF;
            INSERT INTO integration.outbound_proofs(tenant_id,installation_id,registration_id,fence,nonce,issued_at,expires_at,
                installation_revision,reference_id,correlation_id) VALUES(t,i,op,gen_random_uuid(),
                sha256(uuid_send(gen_random_uuid())||uuid_send(gen_random_uuid())||uuid_send(gen_random_uuid())),
                moment,deadline,candidate.installation_revision,candidate.reference_id,c)
                RETURNING outbound_proofs.fence,outbound_proofs.nonce INTO fence,nonce;
            RETURN QUERY SELECT fence,nonce,floor(extract(epoch FROM deadline))::bigint,candidate.reference_id,candidate.payload_mac,
                r.revision,r.purpose,candidate.issuer_url,r.client_id,r.audience,r.scopes,candidate.receiver_origin,r.receiver_key
                FROM integration.outbound_registrations r WHERE (r.tenant_id,r.installation_id,r.id)=(t,i,op);
        END $f$;

        """);
        migrations.Sql(Finish(false));
        migrations.Sql("""
        CREATE FUNCTION platform.outbound_proof_result(t uuid,i uuid,op uuid) RETURNS text
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE binding integration.credential_bindings; p text;
        BEGIN
            PERFORM set_config('crm.tenant_id',t::text,true);
            SELECT r.purpose INTO p FROM integration.outbound_registrations r WHERE (r.tenant_id,r.installation_id,r.id)=(t,i,op);
            IF NOT FOUND OR NOT integration.outbound_verifier_authorized(t,i,p) THEN RETURN NULL; END IF;
            SELECT b.* INTO binding FROM integration.outbound_proofs pr JOIN integration.credential_bindings b ON b.reference_id=pr.reference_id
                WHERE (pr.tenant_id,pr.installation_id,pr.registration_id)=(t,i,op) AND pr.verified_at IS NOT NULL;
            IF NOT FOUND THEN RETURN NULL; END IF;
            IF binding.status<>'active' OR binding.revoked_at IS NOT NULL OR binding.expires_at<=clock_timestamp()
                OR NOT integration.live_installation_authority(t,i) OR NOT integration.outbound_binding_eligible(t,i,binding.reference_id)
                THEN RETURN 'OUTBOUND_ACTIVATION_INELIGIBLE'; END IF;
            RETURN 'OUTBOUND_ACTIVATION_RECORDED';
        END $f$;
        REVOKE ALL ON FUNCTION platform.outbound_proof_result(uuid,uuid,uuid) FROM PUBLIC;
        REVOKE ALL ON FUNCTION platform.outbound_proof_attempt(uuid,uuid,uuid,uuid),platform.finish_outbound_proof(uuid,uuid,uuid,uuid,bytea,uuid) FROM PUBLIC;

        DROP TRIGGER require_installation_proof ON integration.credential_bindings;
        CREATE TRIGGER require_installation_proof BEFORE INSERT OR UPDATE OF status ON integration.credential_bindings
            FOR EACH ROW WHEN (NEW.status='active' AND NEW.direction='inbound') EXECUTE FUNCTION integration.require_installation_proof();
        CREATE FUNCTION integration.require_outbound_proof() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            IF EXISTS(SELECT FROM integration.install_requests WHERE tenant_id=NEW.tenant_id AND installation_id=NEW.installation_id)
                AND NOT EXISTS(SELECT FROM integration.outbound_proofs pr WHERE (pr.tenant_id,pr.installation_id,pr.registration_id,pr.reference_id)
                =(NEW.tenant_id,NEW.installation_id,NEW.operation_id,NEW.reference_id) AND pr.verified_at IS NOT NULL)
                THEN RAISE EXCEPTION 'INSTALLATION_PROOF_REQUIRED' USING ERRCODE='23514'; END IF;
            RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION integration.require_outbound_proof() FROM PUBLIC;
        CREATE TRIGGER require_outbound_proof BEFORE INSERT OR UPDATE OF status ON integration.credential_bindings
            FOR EACH ROW WHEN (NEW.status='active' AND NEW.direction='outbound') EXECUTE FUNCTION integration.require_outbound_proof();
        """);
        migrations.Sql(LiveInstallationAuthority.Reads(true, true, outbound: true));
    }

    internal static string Stage(bool replay) => $$"""
        CREATE OR REPLACE FUNCTION platform.operator_outbound_intent(t uuid,i uuid,op uuid,mac bytea,c uuid)
        RETURNS TABLE(reference_id uuid,status text) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE actor integration.outbound_operator_scopes; reg integration.outbound_registrations; prior uuid; b record;
        BEGIN
            IF t IS NULL OR c IS NULL OR octet_length(mac) IS DISTINCT FROM 32 THEN RETURN; END IF;
            PERFORM set_config('crm.tenant_id',t::text,true);
            SELECT * INTO reg FROM integration.outbound_registrations r WHERE (r.tenant_id,r.installation_id,r.id)=(t,i,op) AND NOT r.disabled;
            IF NOT FOUND THEN RETURN; END IF;
            SELECT s.* INTO actor FROM integration.outbound_operator_scopes s JOIN pg_roles r ON (s.login_oid,s.login_name)=(r.oid,r.rolname)
                WHERE (s.tenant_id,s.installation_id,s.purpose,s.issuer_id)=(t,i,reg.purpose,reg.issuer_id)
                AND r.rolname=session_user AND r.rolcanlogin AND NOT(r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolbypassrls OR r.rolreplication)
                AND NOT EXISTS(SELECT FROM pg_auth_members m WHERE r.oid IN(m.member,m.roleid))
                AND NOT EXISTS(SELECT FROM pg_proc other WHERE other.pronamespace='platform'::regnamespace
                    AND ((other.oid<>'platform.operator_outbound_intent(uuid,uuid,uuid,bytea,uuid)'::regprocedure AND has_function_privilege(r.oid,other.oid,'EXECUTE'))
                        OR has_function_privilege(r.oid,other.oid,'EXECUTE WITH GRANT OPTION'))) FOR SHARE OF s;
            IF NOT FOUND OR platform.binding_manager(t,actor.staff_issuer,actor.staff_subject) IS NOT TRUE
                OR NOT integration.live_installation_authority(t,i) THEN RETURN; END IF;
            PERFORM pg_advisory_xact_lock(hashtextextended(t::text||i::text||reg.purpose,1));
            PERFORM FROM integration.outbound_registrations r JOIN integration.outbound_issuers iss ON iss.id=r.issuer_id
                WHERE (r.tenant_id,r.installation_id,r.id)=(t,i,op) AND NOT r.disabled AND iss.enabled
                AND NOT EXISTS(SELECT FROM integration.outbound_registrations newer WHERE (newer.tenant_id,newer.installation_id,newer.purpose)
                    =(t,i,reg.purpose) AND newer.revision>r.revision) FOR SHARE OF r,iss;
            IF NOT FOUND THEN RETURN; END IF;
            {{(replay ? """
            SELECT cred.* INTO b FROM integration.credential_bindings cred WHERE
                (cred.tenant_id,cred.installation_id,cred.operation_id,cred.direction)=(t,i,op,'outbound') FOR UPDATE;
            IF FOUND AND b.status='active' THEN
                IF b.payload_mac IS DISTINCT FROM mac THEN RAISE EXCEPTION 'PROVISION_SCOPE_CONFLICT' USING ERRCODE='23514'; END IF;
                IF b.revoked_at IS NOT NULL OR b.expires_at<=clock_timestamp() OR NOT integration.outbound_binding_eligible(t,i,b.reference_id) THEN
                    RAISE EXCEPTION 'CREDENTIAL_INELIGIBLE' USING ERRCODE='23514'; END IF;
                RETURN QUERY SELECT b.reference_id,'active'::text; RETURN;
            END IF;
            """ : "")}}
            SELECT cred.reference_id INTO prior FROM integration.outbound_proofs pr JOIN integration.outbound_registrations r
                ON (r.tenant_id,r.installation_id,r.id)=(pr.tenant_id,pr.installation_id,pr.registration_id)
                JOIN integration.credential_bindings cred ON cred.reference_id=pr.reference_id
                WHERE (r.tenant_id,r.installation_id,r.purpose)=(t,i,reg.purpose) AND r.id<>op AND pr.verified_at IS NOT NULL
                    AND cred.status='active' AND cred.revoked_at IS NULL AND cred.expires_at IS NULL FOR UPDATE OF cred;
            IF prior IS NULL THEN
                SELECT * INTO b FROM platform.secret_intent(t,i,'outbound',op,mac,actor.staff_issuer,actor.staff_subject,c);
            ELSE
                SELECT * INTO b FROM platform.rotation_intent(t,i,'outbound',op,mac,actor.staff_issuer,actor.staff_subject,c,prior);
            END IF;
            IF b.ref IS NULL OR b.expected_mac IS DISTINCT FROM mac THEN
                RAISE EXCEPTION 'PROVISION_SCOPE_CONFLICT' USING ERRCODE='23514';
            END IF;
            IF b.state NOT IN('pending','reconcile','active') THEN RETURN; END IF;
            RETURN QUERY SELECT b.ref,b.state;
        END $f$;
        """;

    internal static string Eligible(bool epoch) => $$"""
        CREATE OR REPLACE FUNCTION integration.outbound_binding_eligible(t uuid,i uuid,ref uuid) RETURNS boolean
        LANGUAGE sql VOLATILE SET search_path=pg_catalog AS $f$
            SELECT NOT EXISTS(SELECT FROM integration.install_requests WHERE tenant_id=t AND installation_id=i)
                OR EXISTS(SELECT FROM integration.outbound_proofs pr JOIN integration.outbound_registrations r
                  ON (r.tenant_id,r.installation_id,r.id)=(pr.tenant_id,pr.installation_id,pr.registration_id)
                  JOIN integration.outbound_issuers iss ON iss.id=r.issuer_id
                  JOIN integration.installations x ON (x.tenant_id,x.id)=(r.tenant_id,r.installation_id)
                  JOIN integration.manifest_snapshots snap ON (snap.tenant_id,snap.installation_id,snap.manifest_hash)=(x.tenant_id,x.id,x.approved_hash)
                  WHERE (pr.tenant_id,pr.installation_id,pr.reference_id)=(t,i,ref) AND pr.verified_at IS NOT NULL
                  {{(epoch ? "AND pr.issuer_epoch=iss.trust_epoch" : "")}}
                  AND NOT r.disabled AND iss.enabled AND integration.outbound_grants_match(r.scopes,r.purpose,snap.manifest,x.granted_scopes)
                  FOR SHARE OF iss,r);
        $f$;
        """;

    internal static string Finish(bool epoch) => $$"""
        CREATE OR REPLACE FUNCTION platform.finish_outbound_proof(t uuid,i uuid,op uuid,f uuid,digest bytea,c uuid) RETURNS text
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE candidate record; proof integration.outbound_proofs; p text;
        BEGIN
            IF t IS NULL OR f IS NULL OR c IS NULL OR octet_length(digest) IS DISTINCT FROM 32 THEN RETURN 'OUTBOUND_PROOF_STALE'; END IF;
            PERFORM set_config('crm.tenant_id',t::text,true);
            SELECT r.purpose INTO p FROM integration.outbound_registrations r WHERE (r.tenant_id,r.installation_id,r.id)=(t,i,op);
            IF NOT FOUND OR NOT integration.outbound_verifier_authorized(t,i,p) THEN RETURN 'OUTBOUND_PROOF_STALE'; END IF;
            SELECT * INTO candidate FROM integration.outbound_candidate(t,i,op);
            SELECT * INTO proof FROM integration.outbound_proofs pr WHERE (pr.tenant_id,pr.installation_id,pr.registration_id,pr.fence)=(t,i,op,f) FOR UPDATE;
            IF NOT FOUND THEN RETURN 'OUTBOUND_PROOF_STALE'; END IF;
            IF proof.verified_at IS NOT NULL AND proof.receipt_digest=digest THEN
                RETURN {{(epoch ? "coalesce(platform.outbound_proof_result(t,i,op),'OUTBOUND_PROOF_STALE')" : "'OUTBOUND_ACTIVATION_RECORDED'")}};
            END IF;
            {{(epoch ? """
            IF NOT EXISTS(SELECT FROM integration.outbound_registrations r JOIN integration.outbound_issuers iss ON iss.id=r.issuer_id
                WHERE (r.tenant_id,r.installation_id,r.id)=(t,i,op) AND iss.trust_epoch=proof.issuer_epoch)
                THEN RETURN 'OUTBOUND_PROOF_STALE'; END IF;
            """ : "")}}
            IF candidate.reference_id IS NULL OR (candidate.installation_revision,candidate.reference_id)
                IS DISTINCT FROM (proof.installation_revision,proof.reference_id)
                OR floor(extract(epoch FROM proof.expires_at))<=extract(epoch FROM clock_timestamp()) THEN RETURN 'OUTBOUND_PROOF_STALE'; END IF;
            UPDATE integration.outbound_proofs SET receipt_digest=digest,verified_at=clock_timestamp(),verified_by=session_user,
                retired_registration_id=candidate.prior_registration,
                retirement_requested_at=CASE WHEN candidate.prior_registration IS NOT NULL THEN clock_timestamp() END
                WHERE fence=f;
            UPDATE integration.credential_bindings SET status='active',lease_id=NULL,lease_until=NULL WHERE reference_id=candidate.reference_id;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,'postgres',session_user,'secret.binding.activated',candidate.reference_id,
                jsonb_build_object('reasonToken','OUTBOUND_CREDENTIAL_ACTIVATED','registrationId',op,'purpose',p)::text,c::text);
            RETURN 'OUTBOUND_CREDENTIAL_ACTIVATED';
        END $f$;
        """;

    protected override void Down(MigrationBuilder migrations)
    {
        migrations.Sql(LiveInstallationAuthority.Reads(true, true));
        migrations.Sql("""
        LOCK TABLE integration.outbound_issuers IN ACCESS EXCLUSIVE MODE;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.outbound_issuers) THEN
            RAISE EXCEPTION 'OUTBOUND_ENROLLMENT_ROLLBACK_FENCED' USING ERRCODE='23514';
        END IF; END $f$;
        DROP TRIGGER require_outbound_proof ON integration.credential_bindings;
        DROP FUNCTION integration.require_outbound_proof();
        DROP TRIGGER require_installation_proof ON integration.credential_bindings;
        CREATE TRIGGER require_installation_proof BEFORE INSERT OR UPDATE OF status ON integration.credential_bindings
            FOR EACH ROW WHEN (NEW.status='active') EXECUTE FUNCTION integration.require_installation_proof();
        DROP FUNCTION platform.finish_outbound_proof(uuid,uuid,uuid,uuid,bytea,uuid),platform.outbound_proof_attempt(uuid,uuid,uuid,uuid);
        DROP FUNCTION platform.outbound_proof_result(uuid,uuid,uuid);
        DROP FUNCTION platform.operator_outbound_intent(uuid,uuid,uuid,bytea,uuid);
        DROP FUNCTION integration.outbound_binding_eligible(uuid,uuid,uuid);
        DROP FUNCTION integration.outbound_candidate(uuid,uuid,uuid),integration.outbound_verifier_authorized(uuid,uuid,text);
        DROP FUNCTION integration.outbound_grants_match(text[],text,bytea,text[]);
        DROP TRIGGER outbound_enrollment_serialization ON integration.outbound_registrations;
        DROP FUNCTION integration.lock_outbound_enrollment();
        DROP TABLE integration.outbound_proofs,integration.outbound_verifiers;
        """);
    }
}
