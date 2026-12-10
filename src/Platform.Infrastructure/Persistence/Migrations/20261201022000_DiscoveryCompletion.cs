using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201022000_DiscoveryCompletion")]
public sealed class DiscoveryCompletion : Migration
{
    private const string Signature = "(uuid,uuid,bytea,jsonb,text,text,bytea,text,bytea,text,text,uuid)";

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        ALTER FUNCTION platform.stage_verified_release{{Signature}} RENAME TO record_verified_release;
        CREATE FUNCTION platform.stage_verified_release(t uuid,i uuid,m bytea,bundle jsonb,module text,k text,
            fingerprint bytea,source text,signature_envelope bytea,iss text,sub text,c uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN 'INSTALLATION_FORBIDDEN'; END IF;
            IF EXISTS(SELECT FROM integration.install_requests WHERE tenant_id=t AND installation_id=i)
                THEN RETURN 'INSTALLATION_VERIFIER_REQUIRED'; END IF;
            RETURN platform.record_verified_release(t,i,m,bundle,module,k,fingerprint,source,signature_envelope,iss,sub,c);
        END $f$;
        REVOKE ALL ON FUNCTION platform.stage_verified_release{{Signature}} FROM PUBLIC;
        DO $transfer$ DECLARE r text; BEGIN
            FOR r IN SELECT roles.rolname FROM pg_proc p CROSS JOIN LATERAL aclexplode(p.proacl) a
                JOIN pg_roles roles ON roles.oid=a.grantee
                WHERE p.oid='platform.record_verified_release{{Signature}}'::regprocedure
                AND a.grantee<>p.proowner AND a.privilege_type='EXECUTE'
            LOOP
                EXECUTE format('GRANT EXECUTE ON FUNCTION platform.stage_verified_release{{Signature}} TO %I',r);
                EXECUTE format('REVOKE ALL ON FUNCTION platform.record_verified_release{{Signature}} FROM %I',r);
            END LOOP;
        END $transfer$;
        CREATE FUNCTION platform.fail_install_discovery(t uuid,i uuid,v bigint,reason text,correlation text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RETURN false; END IF;
            PERFORM FROM integration.installations WHERE tenant_id=t AND id=i AND state='discovered' AND revision=v FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            UPDATE integration.discovery_work SET status='failed',failure_reason=reason,failure_correlation=correlation
                WHERE tenant_id=t AND installation_id=i AND status='pending';
            IF NOT FOUND THEN RETURN false; END IF;
            UPDATE integration.installations SET revision=revision+1 WHERE tenant_id=t AND id=i;
            RETURN true;
        END $f$;
        CREATE FUNCTION platform.finish_install_discovery(t uuid,i uuid,v bigint,m bytea,bundle jsonb,module text,k text,
            fingerprint bytea,source text,signature_envelope bytea,c uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE request integration.install_requests; outcome text;
        BEGIN
            IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RETURN 'INSTALLATION_FORBIDDEN'; END IF;
            PERFORM FROM integration.installations WHERE tenant_id=t AND id=i AND revision=v AND state='discovered' FOR UPDATE;
            IF NOT FOUND OR NOT EXISTS(SELECT FROM integration.discovery_work WHERE tenant_id=t AND installation_id=i
                AND status='pending') THEN RETURN 'INSTALLATION_STALE'; END IF;
            SELECT * INTO STRICT request FROM integration.install_requests WHERE tenant_id=t AND installation_id=i;
            IF request.manifest_url IS DISTINCT FROM source THEN RETURN 'INSTALLATION_SOURCE_INVALID'; END IF;
            outcome := platform.record_verified_release(t,i,m,bundle,module,k,fingerprint,source,signature_envelope,
                request.actor_issuer,request.actor_subject,c);
            IF outcome='INSTALLATION_STAGED' THEN
                UPDATE integration.discovery_work SET status='completed' WHERE tenant_id=t AND installation_id=i;
            END IF;
            RETURN outcome;
        END $f$;
        REVOKE ALL ON FUNCTION platform.fail_install_discovery(uuid,uuid,bigint,text,text),
            platform.finish_install_discovery(uuid,uuid,bigint,bytea,jsonb,text,text,bytea,text,bytea,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        LOCK TABLE integration.install_requests IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.install_requests NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.install_requests) THEN RAISE EXCEPTION 'retain receipt verification fence'; END IF;
        END $f$;
        ALTER TABLE integration.install_requests FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.fail_install_discovery(uuid,uuid,bigint,text,text),
            platform.finish_install_discovery(uuid,uuid,bigint,bytea,jsonb,text,text,bytea,text,bytea,uuid);
        DO $transfer$ DECLARE r text; BEGIN
            FOR r IN SELECT roles.rolname FROM pg_proc p CROSS JOIN LATERAL aclexplode(p.proacl) a
                JOIN pg_roles roles ON roles.oid=a.grantee
                WHERE p.oid='platform.stage_verified_release{{Signature}}'::regprocedure
                AND a.grantee<>p.proowner AND a.privilege_type='EXECUTE'
            LOOP
                EXECUTE format('GRANT EXECUTE ON FUNCTION platform.record_verified_release{{Signature}} TO %I',r);
            END LOOP;
        END $transfer$;
        DROP FUNCTION platform.stage_verified_release{{Signature}};
        ALTER FUNCTION platform.record_verified_release{{Signature}} RENAME TO stage_verified_release;
        """);
}
