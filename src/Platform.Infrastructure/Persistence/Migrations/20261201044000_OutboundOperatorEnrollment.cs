using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201044000_OutboundOperatorEnrollment")]
public sealed class OutboundOperatorEnrollment : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE TABLE integration.outbound_operator_scopes (
            login_oid oid NOT NULL, login_name name NOT NULL,
            tenant_id uuid NOT NULL, installation_id uuid NOT NULL, purpose text NOT NULL CHECK (purpose IN ('panel','action')),
            issuer_id uuid NOT NULL REFERENCES integration.outbound_issuers(id), staff_issuer text NOT NULL, staff_subject text NOT NULL,
            PRIMARY KEY(login_oid,tenant_id,installation_id,purpose,issuer_id),
            FOREIGN KEY(tenant_id,installation_id) REFERENCES integration.installations(tenant_id,id)
        );
        ALTER TABLE integration.outbound_operator_scopes ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.outbound_operator_scopes FORCE ROW LEVEL SECURITY;
        CREATE POLICY outbound_operator_tenant ON integration.outbound_operator_scopes USING
            (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.outbound_operator_scopes FROM PUBLIC;
        ALTER TABLE integration.outbound_registrations ADD COLUMN enrolled_by name, ADD COLUMN correlation_id uuid;
        CREATE FUNCTION platform.enroll_outbound_registration(t uuid,i uuid,p text,enrolled_issuer uuid,candidate uuid,
            client text,aud text,grants text[],receiver bytea,rev bigint,correlation uuid) RETURNS text
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE actor integration.outbound_operator_scopes; existing integration.outbound_registrations; latest bigint;
        BEGIN
            IF correlation IS NULL OR candidate IS NULL OR rev IS NULL OR rev<1 THEN RETURN 'OUTBOUND_ENROLLMENT_INVALID'; END IF;
            PERFORM set_config('crm.tenant_id',t::text,true);
            SELECT s.* INTO actor FROM integration.outbound_operator_scopes s JOIN pg_roles r
              ON (r.oid,r.rolname)=(s.login_oid,s.login_name)
              WHERE r.rolname=session_user AND r.rolcanlogin AND NOT(r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolbypassrls)
                AND NOT EXISTS (SELECT FROM pg_auth_members m WHERE r.oid IN(m.member,m.roleid))
                AND NOT EXISTS (SELECT FROM pg_proc other WHERE other.pronamespace='platform'::regnamespace
                    AND (other.oid<>'platform.enroll_outbound_registration(uuid,uuid,text,uuid,uuid,text,text,text[],bytea,bigint,uuid)'::regprocedure
                        AND has_function_privilege(r.oid,other.oid,'EXECUTE') OR has_function_privilege(r.oid,other.oid,'EXECUTE WITH GRANT OPTION')))
                AND (s.tenant_id,s.installation_id,s.purpose,s.issuer_id)=(t,i,p,enrolled_issuer) FOR SHARE OF s;
            IF NOT FOUND OR platform.binding_manager(t,actor.staff_issuer,actor.staff_subject) IS NOT TRUE THEN
                RETURN 'OUTBOUND_ENROLLMENT_DENIED';
            END IF;
            PERFORM FROM integration.outbound_issuers WHERE id=enrolled_issuer AND enabled FOR SHARE;
            IF NOT FOUND THEN RETURN 'OUTBOUND_ENROLLMENT_DENIED'; END IF;
            PERFORM integration.lock_provisioning_installation(t,i);
            SELECT * INTO existing FROM integration.outbound_registrations WHERE tenant_id=t AND id=candidate;
            IF FOUND THEN
                IF (existing.installation_id,existing.purpose,existing.issuer_id,existing.client_id,existing.audience,
                    existing.scopes,existing.receiver_key,existing.revision,existing.disabled)
                    IS NOT DISTINCT FROM (i,p,enrolled_issuer,client,aud,grants,receiver,rev,false)
                THEN RETURN 'OUTBOUND_ENROLLED'; END IF;
                RETURN 'OUTBOUND_ENROLLMENT_CONFLICT';
            END IF;
            SELECT max(revision) INTO latest FROM integration.outbound_registrations
                WHERE tenant_id=t AND installation_id=i AND purpose=p;
            IF rev<>coalesce(latest,0)+1 THEN RETURN 'OUTBOUND_ENROLLMENT_CONFLICT'; END IF;
            INSERT INTO integration.outbound_registrations(id,tenant_id,installation_id,purpose,issuer_id,
                client_id,audience,scopes,receiver_key,revision,enrolled_by,correlation_id)
                VALUES(candidate,t,i,p,enrolled_issuer,client,aud,grants,receiver,rev,session_user,correlation);
            RETURN 'OUTBOUND_ENROLLED';
        EXCEPTION WHEN unique_violation THEN RETURN 'OUTBOUND_ENROLLMENT_CONFLICT';
            WHEN check_violation OR not_null_violation THEN RETURN 'OUTBOUND_ENROLLMENT_INVALID';
        END $f$;
        REVOKE ALL ON FUNCTION platform.enroll_outbound_registration(uuid,uuid,text,uuid,uuid,text,text,text[],bytea,bigint,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.outbound_issuers IN ACCESS EXCLUSIVE MODE;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.outbound_issuers) THEN
                RAISE EXCEPTION 'OUTBOUND_ENROLLMENT_ROLLBACK_FENCED' USING ERRCODE='23514';
            END IF;
        END $f$;
        DROP FUNCTION platform.enroll_outbound_registration(uuid,uuid,text,uuid,uuid,text,text,text[],bytea,bigint,uuid);
        ALTER TABLE integration.outbound_registrations DROP COLUMN enrolled_by, DROP COLUMN correlation_id;
        DROP TABLE integration.outbound_operator_scopes;
        """);
}
