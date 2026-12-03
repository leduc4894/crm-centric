using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201084000_OutboundObservedExpiry")]
public sealed class OutboundObservedExpiry : Migration
{
    protected override void Up(MigrationBuilder migrations)
    {
        migrations.Sql(VerifierAuthority(true));
        migrations.Sql("""
            ALTER TABLE integration.outbound_proofs ADD COLUMN observed_token_exp bigint CHECK(observed_token_exp>0);
            ALTER TABLE integration.outbound_retirements ADD COLUMN issuer_all_tokens_expire_by timestamptz,
                ADD COLUMN issuer_bound_evidence uuid, ADD COLUMN issuer_bound_recorded_by name,
                ADD CHECK((issuer_all_tokens_expire_by IS NULL)=(issuer_bound_evidence IS NULL)
                    AND (issuer_all_tokens_expire_by IS NULL)=(issuer_bound_recorded_by IS NULL)
                    AND (issuer_all_tokens_expire_by IS NULL OR (attested_at IS NOT NULL AND isfinite(issuer_all_tokens_expire_by))));
            CREATE FUNCTION platform.record_outbound_token_expiry(t uuid,i uuid,op uuid,f uuid,exp bigint) RETURNS boolean
            LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
            DECLARE p text;
            BEGIN
                PERFORM set_config('crm.tenant_id',t::text,true);
                SELECT r.purpose INTO p FROM integration.outbound_registrations r WHERE (r.tenant_id,r.installation_id,r.id)=(t,i,op);
                IF NOT FOUND OR NOT integration.outbound_verifier_authorized(t,i,p) OR exp IS NULL OR exp<=extract(epoch FROM clock_timestamp()) THEN RETURN false; END IF;
                UPDATE integration.outbound_proofs SET observed_token_exp=exp
                    WHERE (tenant_id,installation_id,registration_id,fence)=(t,i,op,f) AND verified_at IS NULL
                    AND expires_at>clock_timestamp() AND (observed_token_exp IS NULL OR observed_token_exp=exp);
                RETURN FOUND;
            END $f$;
            REVOKE ALL ON FUNCTION platform.record_outbound_token_expiry(uuid,uuid,uuid,uuid,bigint) FROM PUBLIC;
            CREATE FUNCTION integration.require_observed_token() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
            BEGIN
                IF OLD.verified_at IS NULL AND NEW.verified_at IS NOT NULL AND
                    (NEW.observed_token_exp IS NULL OR NEW.observed_token_exp<=extract(epoch FROM clock_timestamp()))
                    THEN RAISE EXCEPTION 'OUTBOUND_PROOF_STALE' USING ERRCODE='23514'; END IF;
                RETURN NEW;
            END $f$;
            REVOKE ALL ON FUNCTION integration.require_observed_token() FROM PUBLIC;
            CREATE TRIGGER require_observed_token BEFORE UPDATE OF verified_at ON integration.outbound_proofs
                FOR EACH ROW EXECUTE FUNCTION integration.require_observed_token();
            """);
    }
    private static string VerifierAuthority(bool recordExpiry) => $$"""
        CREATE OR REPLACE FUNCTION integration.outbound_verifier_authorized(t uuid,i uuid,p text) RETURNS boolean
        LANGUAGE sql VOLATILE SET search_path=pg_catalog AS $f$
            SELECT EXISTS(SELECT FROM integration.outbound_verifiers v JOIN pg_roles r ON (r.oid,r.rolname)=(v.login_oid,v.login_name)
              WHERE (v.tenant_id,v.installation_id,v.purpose)=(t,i,p) AND r.rolname=session_user AND r.rolcanlogin
              AND NOT(r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolbypassrls OR r.rolreplication)
              AND NOT EXISTS(SELECT FROM pg_auth_members m WHERE r.oid IN(m.member,m.roleid))
              AND NOT EXISTS(SELECT FROM pg_proc other WHERE other.pronamespace='platform'::regnamespace AND
                ((other.proname NOT IN('outbound_proof_attempt','finish_outbound_proof','outbound_proof_result'{{(recordExpiry ? ",'record_outbound_token_expiry'" : "")}}) AND has_function_privilege(r.oid,other.oid,'EXECUTE'))
                OR has_function_privilege(r.oid,other.oid,'EXECUTE WITH GRANT OPTION'))) FOR SHARE OF v);
        $f$;
        """;

    protected override void Down(MigrationBuilder migrations)
    {
        migrations.Sql("""
            LOCK TABLE integration.outbound_issuers IN ACCESS EXCLUSIVE MODE;
            DO $f$ BEGIN IF EXISTS(SELECT FROM integration.outbound_issuers) THEN
                RAISE EXCEPTION 'OUTBOUND_ENROLLMENT_ROLLBACK_FENCED' USING ERRCODE='23514'; END IF; END $f$;
            DROP TRIGGER require_observed_token ON integration.outbound_proofs;
            DROP FUNCTION integration.require_observed_token(),platform.record_outbound_token_expiry(uuid,uuid,uuid,uuid,bigint);
            ALTER TABLE integration.outbound_proofs DROP COLUMN observed_token_exp;
            ALTER TABLE integration.outbound_retirements DROP COLUMN issuer_all_tokens_expire_by,DROP COLUMN issuer_bound_evidence,DROP COLUMN issuer_bound_recorded_by;
            """);
        migrations.Sql(VerifierAuthority(false));
    }
}
