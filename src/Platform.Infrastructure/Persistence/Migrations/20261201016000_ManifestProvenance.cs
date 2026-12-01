using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201016000_ManifestProvenance")]
public sealed class ManifestProvenance : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE integration.manifest_proofs(
            tenant_id uuid NOT NULL, installation_id uuid NOT NULL, manifest_hash bytea NOT NULL,
            module_id text NOT NULL, key_id text NOT NULL CHECK(key_id ~ '^[A-Za-z0-9_-]{1,64}$'),
            key_fingerprint bytea NOT NULL CHECK(octet_length(key_fingerprint)=32),
            manifest_source text NOT NULL, source_hash bytea NOT NULL CHECK(source_hash=sha256(convert_to(manifest_source,'UTF8'))),
            sidecar bytea NOT NULL CHECK(octet_length(sidecar) BETWEEN 1 AND 4096),
            actor_issuer text NOT NULL, actor_subject text NOT NULL, correlation_id uuid NOT NULL, recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(tenant_id,installation_id,manifest_hash,key_id,key_fingerprint,source_hash),
            FOREIGN KEY(tenant_id,installation_id,manifest_hash) REFERENCES integration.manifest_snapshots
        );
        ALTER TABLE integration.manifest_proofs ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.manifest_proofs FORCE ROW LEVEL SECURITY;
        CREATE POLICY proof_read ON integration.manifest_proofs FOR SELECT
            USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        CREATE POLICY proof_append ON integration.manifest_proofs FOR INSERT
            WITH CHECK(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        CREATE INDEX manifest_proof_publisher ON integration.manifest_proofs(module_id,key_id,key_fingerprint);
        -- Remove the old app-role grants on systems already running the previous migration.
        DO $revoke$ DECLARE role_name text; BEGIN
            FOR role_name IN SELECT r.rolname FROM pg_proc p CROSS JOIN LATERAL aclexplode(p.proacl) a
                JOIN pg_roles r ON r.oid=a.grantee WHERE p.oid=
                'platform.stage_manifest_release(uuid,uuid,bytea,jsonb,text,text,uuid)'::regprocedure
                AND a.grantee<>p.proowner AND a.privilege_type='EXECUTE'
            LOOP EXECUTE format('REVOKE EXECUTE ON FUNCTION platform.stage_manifest_release(uuid,uuid,bytea,jsonb,text,text,uuid) FROM %I',role_name);
            END LOOP;
        END $revoke$;
        CREATE FUNCTION platform.stage_verified_release(t uuid,i uuid,m bytea,bundle jsonb,module text,k text,
            fingerprint bytea,source text,signature_envelope bytea,iss text,sub text,c uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE outcome text;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN 'INSTALLATION_FORBIDDEN'; END IF;
            IF (convert_from(m,'UTF8')::jsonb->>'moduleId') IS DISTINCT FROM module
                OR (convert_from(signature_envelope,'UTF8')::jsonb->>'keyId') IS DISTINCT FROM k
                THEN RETURN 'MANIFEST_SIGNATURE_INVALID'; END IF;
            outcome := platform.stage_manifest_release(t,i,m,bundle,iss,sub,c);
            IF outcome='INSTALLATION_STAGED' THEN
                INSERT INTO integration.manifest_proofs(tenant_id,installation_id,manifest_hash,module_id,key_id,
                    key_fingerprint,manifest_source,source_hash,sidecar,actor_issuer,actor_subject,correlation_id)
                    VALUES(t,i,sha256(m),module,k,fingerprint,source,sha256(convert_to(source,'UTF8')),signature_envelope,iss,sub,c) ON CONFLICT DO NOTHING;
            END IF;
            RETURN outcome;
        END $f$;
        REVOKE ALL ON FUNCTION platform.stage_verified_release(uuid,uuid,bytea,jsonb,text,text,bytea,text,bytea,text,text,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE integration.manifest_proofs IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.manifest_proofs NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.manifest_proofs) THEN RAISE EXCEPTION 'manifest proofs exist; use a forward fix'; END IF;
        END $f$;
        DROP FUNCTION platform.stage_verified_release(uuid,uuid,bytea,jsonb,text,text,bytea,text,bytea,text,text,uuid);
        DROP TABLE integration.manifest_proofs;
        """);
}
