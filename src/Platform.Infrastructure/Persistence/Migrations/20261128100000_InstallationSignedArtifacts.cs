using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// No production grants: signature verification must happen against the locked
// current trust snapshot in the same transaction before this storage boundary.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128100000_InstallationSignedArtifacts")]
public sealed class InstallationSignedArtifacts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installation_manifest_snapshots ADD COLUMN sidecar_bytes bytea;
        ALTER TABLE platform.installation_manifest_snapshots ADD COLUMN sidecar_hash text;
        ALTER TABLE platform.installation_manifest_snapshots ADD COLUMN publisher_key_id text;
        ALTER TABLE platform.installation_manifest_snapshots ADD COLUMN sidecar_url text;
        ALTER TABLE platform.installation_manifest_snapshots ADD CONSTRAINT installation_sidecar_shape CHECK (
          (sidecar_bytes IS NULL AND sidecar_hash IS NULL AND publisher_key_id IS NULL AND sidecar_url IS NULL) OR
          (sidecar_bytes IS NOT NULL AND octet_length(sidecar_bytes) BETWEEN 1 AND 4096 AND sidecar_hash IS NOT NULL
            AND sidecar_hash=encode(sha256(sidecar_bytes),'hex') AND publisher_key_id IS NOT NULL
            AND publisher_key_id ~ '^[A-Za-z0-9_-]{1,64}$' AND sidecar_url IS NOT NULL AND length(sidecar_url)<=2057)
        );
        CREATE FUNCTION platform.lock_installation_actor(p_tenant uuid,p_work uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_issuer text; v_subject text;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'installation actor lock requires read committed'; END IF;
          IF p_tenant IS NULL OR p_work IS NULL THEN RETURN false; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT i.actor_issuer,i.actor_subject INTO v_issuer,v_subject FROM platform.installations i
            JOIN platform.installation_work w ON w.tenant_id=i.tenant_id AND w.installation_id=i.id
            WHERE w.tenant_id=p_tenant AND w.id=p_work;
          IF NOT FOUND OR NOT platform.lock_active_membership(v_issuer,v_subject,p_tenant)
            OR NOT platform.lock_verified_staff(v_issuer,v_subject) THEN RETURN false; END IF;
          RETURN EXISTS(SELECT FROM platform.memberships m WHERE m.tenant_id=p_tenant AND m.issuer=v_issuer
            AND m.subject=v_subject AND m.status='active' AND m.role IN ('owner','admin'));
        END $f$;
        CREATE FUNCTION platform.store_installation_signed_manifest(p_tenant uuid,p_work uuid,p_token bigint,p_trust bigint,p_bytes bytea,
          p_module text,p_version text,p_hash text,p_scopes text[],p_origins text[],p_schema_origins text[],
          p_source text,p_sidecar bytea,p_key text,p_sidecar_url text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_installation uuid; v_requested text;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'signed manifest store requires read committed isolation'; END IF;
          IF p_tenant IS NULL OR p_work IS NULL OR p_source IS NULL OR length(p_source) NOT BETWEEN 1 AND 2048
            OR p_sidecar IS NULL OR octet_length(p_sidecar) NOT BETWEEN 1 AND 4096 OR p_key IS NULL OR p_key !~ '^[A-Za-z0-9_-]{1,64}$'
            OR p_sidecar_url IS NULL OR p_sidecar_url<>p_source||'.sig.json' THEN RETURN false; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT i.id,i.manifest_url INTO v_installation,v_requested FROM platform.installations i
            JOIN platform.installation_work w ON w.tenant_id=i.tenant_id AND w.installation_id=i.id
            WHERE w.tenant_id=p_tenant AND w.id=p_work;
          IF NOT FOUND OR v_requested<>p_source THEN RETURN false; END IF;
          IF NOT platform.store_installation_manifest(p_tenant,p_work,p_token,p_trust,p_bytes,p_module,p_version,p_hash,p_scopes,p_origins,p_schema_origins) THEN RETURN false; END IF;
          -- The inner function holds the installation and work locks now.
          IF NOT EXISTS (SELECT FROM platform.installations i WHERE i.tenant_id=p_tenant AND i.id=v_installation AND i.manifest_url=p_source) THEN
            RAISE EXCEPTION 'installation manifest identity changed';
          END IF;
          UPDATE platform.installation_manifest_snapshots SET sidecar_bytes=p_sidecar,sidecar_hash=encode(sha256(p_sidecar),'hex'),
            publisher_key_id=p_key,sidecar_url=p_sidecar_url WHERE tenant_id=p_tenant AND installation_id=v_installation;
          IF NOT FOUND THEN RAISE EXCEPTION 'installation snapshot unavailable'; END IF;
          RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text) FROM PUBLIC;
        REVOKE ALL ON FUNCTION platform.lock_installation_actor(uuid,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'signed manifest downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_manifest_snapshots IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_manifest_snapshots WHERE sidecar_bytes IS NOT NULL) THEN
              RAISE EXCEPTION 'signed installation manifest exists; use a forward fix';
            END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.store_installation_signed_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[],text,bytea,text,text);
        DROP FUNCTION platform.lock_installation_actor(uuid,uuid);
        ALTER TABLE platform.installation_manifest_snapshots DROP CONSTRAINT installation_sidecar_shape;
        ALTER TABLE platform.installation_manifest_snapshots DROP COLUMN sidecar_url, DROP COLUMN publisher_key_id, DROP COLUMN sidecar_hash, DROP COLUMN sidecar_bytes;
        """);
}
