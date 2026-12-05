using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201046000_OutboundIssuerRetirement")]
public sealed class OutboundIssuerRetirement : Migration
{
    protected override void Up(MigrationBuilder migrations)
    {
        migrations.Sql("""
        ALTER TABLE integration.outbound_issuers ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.outbound_issuers FORCE ROW LEVEL SECURITY;
        CREATE POLICY outbound_issuer_owner ON integration.outbound_issuers TO CURRENT_USER USING(true);
        ALTER POLICY outbound_registration_tenant ON integration.outbound_registrations TO CURRENT_USER;
        ALTER POLICY outbound_operator_tenant ON integration.outbound_operator_scopes TO CURRENT_USER;
        ALTER POLICY outbound_verifier_tenant ON integration.outbound_verifiers TO CURRENT_USER;
        ALTER POLICY outbound_proof_tenant ON integration.outbound_proofs TO CURRENT_USER;
        ALTER TABLE integration.outbound_issuers ADD COLUMN trust_epoch bigint NOT NULL DEFAULT 1;
        ALTER TABLE integration.outbound_proofs ADD COLUMN issuer_epoch bigint;
        CREATE FUNCTION integration.protect_outbound_issuer() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            IF (NEW.id,NEW.issuer) IS DISTINCT FROM (OLD.id,OLD.issuer) THEN
                RAISE EXCEPTION 'OUTBOUND_ISSUER_IMMUTABLE' USING ERRCODE='23514'; END IF;
            NEW.trust_epoch:=OLD.trust_epoch+CASE WHEN NEW.enabled<>OLD.enabled THEN 1 ELSE 0 END;
            RETURN NEW;
        END $f$;
        CREATE TRIGGER protect_outbound_issuer BEFORE UPDATE ON integration.outbound_issuers
            FOR EACH ROW EXECUTE FUNCTION integration.protect_outbound_issuer();
        CREATE FUNCTION integration.protect_outbound_registration() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            IF (to_jsonb(NEW)-'disabled') IS DISTINCT FROM (to_jsonb(OLD)-'disabled') OR (OLD.disabled AND NOT NEW.disabled) THEN
                RAISE EXCEPTION 'OUTBOUND_REGISTRATION_IMMUTABLE' USING ERRCODE='23514'; END IF;
            RETURN NEW;
        END $f$;
        CREATE TRIGGER protect_outbound_registration BEFORE UPDATE ON integration.outbound_registrations
            FOR EACH ROW EXECUTE FUNCTION integration.protect_outbound_registration();
        CREATE FUNCTION integration.pin_outbound_issuer_epoch() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            SELECT iss.trust_epoch INTO STRICT NEW.issuer_epoch FROM integration.outbound_registrations r
                JOIN integration.outbound_issuers iss ON r.issuer_id=iss.id AND iss.enabled
                WHERE (r.tenant_id,r.installation_id,r.id)=(NEW.tenant_id,NEW.installation_id,NEW.registration_id) FOR SHARE OF iss,r;
            RETURN NEW;
        END $f$;
        CREATE TRIGGER pin_outbound_issuer_epoch BEFORE INSERT ON integration.outbound_proofs
            FOR EACH ROW EXECUTE FUNCTION integration.pin_outbound_issuer_epoch();
        REVOKE ALL ON FUNCTION integration.protect_outbound_issuer(),integration.protect_outbound_registration(),
            integration.pin_outbound_issuer_epoch() FROM PUBLIC;
        CREATE TABLE integration.outbound_retirements (
            tenant_id uuid NOT NULL, installation_id uuid NOT NULL, registration_id uuid PRIMARY KEY REFERENCES integration.outbound_registrations(id),
            requested_at timestamptz NOT NULL DEFAULT clock_timestamp(), correlation_id uuid NOT NULL DEFAULT gen_random_uuid(),
            attested_at timestamptz, attested_by name, external_evidence uuid, attestation_correlation uuid,
            CHECK ((attested_at IS NULL)=(attested_by IS NULL) AND (attested_at IS NULL)=(external_evidence IS NULL)
                AND (attested_at IS NULL)=(attestation_correlation IS NULL))
        );
        ALTER TABLE integration.outbound_retirements ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.outbound_retirements FORCE ROW LEVEL SECURITY;
        CREATE POLICY outbound_retirement_tenant ON integration.outbound_retirements TO CURRENT_USER
            USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.outbound_retirements FROM PUBLIC;
        CREATE FUNCTION integration.request_outbound_retirement() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            INSERT INTO integration.outbound_retirements(tenant_id,installation_id,registration_id)
                SELECT r.tenant_id,r.installation_id,r.id FROM integration.outbound_registrations r
                WHERE (r.tenant_id,r.installation_id,r.id)=(NEW.tenant_id,NEW.installation_id,NEW.operation_id)
                ON CONFLICT(registration_id) DO NOTHING;
            RETURN NULL;
        END $f$;
        REVOKE ALL ON FUNCTION integration.request_outbound_retirement() FROM PUBLIC;
        CREATE TRIGGER request_outbound_retirement AFTER UPDATE OF status,expires_at,revoked_at ON integration.credential_bindings
            FOR EACH ROW WHEN(NEW.direction='outbound' AND (NEW.revoked_at IS NOT NULL OR NEW.status='revoked' OR NEW.expires_at IS NOT NULL))
            EXECUTE FUNCTION integration.request_outbound_retirement();

        -- Discover tenant IDs as table owner inside the migration transaction, then run each backfill tenant-scoped.
        ALTER TABLE integration.outbound_registrations NO FORCE ROW LEVEL SECURITY;
        DO $f$ DECLARE t uuid; previous text:=current_setting('crm.tenant_id',true);
        BEGIN
            FOR t IN SELECT DISTINCT tenant_id FROM integration.outbound_registrations LOOP
                PERFORM set_config('crm.tenant_id',t::text,true);
                INSERT INTO integration.outbound_retirements(tenant_id,installation_id,registration_id)
                    SELECT r.tenant_id,r.installation_id,r.id FROM integration.outbound_registrations r
                    JOIN integration.credential_bindings b ON (b.tenant_id,b.installation_id,b.operation_id)=(r.tenant_id,r.installation_id,r.id)
                    WHERE r.tenant_id=t AND b.direction='outbound' AND (b.revoked_at IS NOT NULL OR b.status='revoked' OR b.expires_at IS NOT NULL)
                    ON CONFLICT(registration_id) DO NOTHING;
            END LOOP;
            PERFORM set_config('crm.tenant_id',coalesce(previous,''),true);
        END $f$;
        ALTER TABLE integration.outbound_registrations FORCE ROW LEVEL SECURITY;

        CREATE FUNCTION platform.attest_outbound_retirement(t uuid,i uuid,op uuid,evidence uuid,c uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE authority integration.outbound_operator_scopes; existing uuid;
        BEGIN
            IF t IS NULL OR evidence IS NULL OR c IS NULL THEN RETURN 'OUTBOUND_RETIREMENT_DENIED'; END IF;
            PERFORM set_config('crm.tenant_id',t::text,true);
            SELECT s.* INTO authority FROM integration.outbound_registrations reg
                JOIN integration.outbound_operator_scopes s ON (s.tenant_id,s.installation_id,s.purpose,s.issuer_id)
                    =(reg.tenant_id,reg.installation_id,reg.purpose,reg.issuer_id)
                JOIN pg_roles r ON (r.oid,r.rolname)=(s.login_oid,s.login_name)
                WHERE (reg.tenant_id,reg.installation_id,reg.id)=(t,i,op) AND r.rolname=session_user AND r.rolcanlogin
                    AND NOT(r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolbypassrls OR r.rolreplication)
                    AND NOT EXISTS(SELECT FROM pg_auth_members m WHERE r.oid IN(m.member,m.roleid))
                    AND NOT EXISTS(SELECT FROM pg_proc other WHERE other.pronamespace='platform'::regnamespace
                        AND ((other.oid<>'platform.attest_outbound_retirement(uuid,uuid,uuid,uuid,uuid)'::regprocedure
                        AND has_function_privilege(r.oid,other.oid,'EXECUTE')) OR has_function_privilege(r.oid,other.oid,'EXECUTE WITH GRANT OPTION')))
                FOR SHARE OF s;
            IF NOT FOUND OR platform.binding_manager(t,authority.staff_issuer,authority.staff_subject) IS NOT TRUE THEN RETURN 'OUTBOUND_RETIREMENT_DENIED'; END IF;
            SELECT external_evidence INTO existing FROM integration.outbound_retirements q
                WHERE (q.tenant_id,q.installation_id,q.registration_id)=(t,i,op) FOR UPDATE;
            IF NOT FOUND THEN RETURN 'OUTBOUND_RETIREMENT_DENIED'; END IF;
            IF existing IS NOT NULL AND existing<>evidence THEN RETURN 'OUTBOUND_RETIREMENT_CONFLICT'; END IF;
            IF existing IS NULL THEN UPDATE integration.outbound_retirements SET attested_at=clock_timestamp(),attested_by=session_user,
                external_evidence=evidence,attestation_correlation=c WHERE registration_id=op; END IF;
            RETURN 'OUTBOUND_RETIREMENT_ATTESTED';
        END $f$;
        REVOKE ALL ON FUNCTION platform.attest_outbound_retirement(uuid,uuid,uuid,uuid,uuid) FROM PUBLIC;
        """);
        migrations.Sql(OutboundProofCutover.Stage(true));
        migrations.Sql(OutboundProofCutover.Eligible(true));
        migrations.Sql(OutboundProofCutover.Finish(true));
    }

    protected override void Down(MigrationBuilder migrations)
    {
        migrations.Sql(OutboundProofCutover.Stage(false));
        migrations.Sql(OutboundProofCutover.Eligible(false));
        migrations.Sql(OutboundProofCutover.Finish(false));
        migrations.Sql("""
        LOCK TABLE integration.outbound_issuers IN ACCESS EXCLUSIVE MODE;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.outbound_issuers) THEN
            RAISE EXCEPTION 'OUTBOUND_ENROLLMENT_ROLLBACK_FENCED' USING ERRCODE='23514';
        END IF; END $f$;
        ALTER POLICY outbound_registration_tenant ON integration.outbound_registrations TO PUBLIC;
        ALTER POLICY outbound_operator_tenant ON integration.outbound_operator_scopes TO PUBLIC;
        ALTER POLICY outbound_verifier_tenant ON integration.outbound_verifiers TO PUBLIC;
        ALTER POLICY outbound_proof_tenant ON integration.outbound_proofs TO PUBLIC;
        DROP POLICY outbound_issuer_owner ON integration.outbound_issuers;
        ALTER TABLE integration.outbound_issuers NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.outbound_issuers DISABLE ROW LEVEL SECURITY;
        DROP TRIGGER request_outbound_retirement ON integration.credential_bindings;
        DROP FUNCTION integration.request_outbound_retirement(),platform.attest_outbound_retirement(uuid,uuid,uuid,uuid,uuid);
        DROP TABLE integration.outbound_retirements;
        DROP TRIGGER protect_outbound_issuer ON integration.outbound_issuers;
        DROP TRIGGER protect_outbound_registration ON integration.outbound_registrations;
        DROP TRIGGER pin_outbound_issuer_epoch ON integration.outbound_proofs;
        DROP FUNCTION integration.protect_outbound_issuer(),integration.protect_outbound_registration(),integration.pin_outbound_issuer_epoch();
        ALTER TABLE integration.outbound_proofs DROP COLUMN issuer_epoch;
        ALTER TABLE integration.outbound_issuers DROP COLUMN trust_epoch;
        """);
    }
}
