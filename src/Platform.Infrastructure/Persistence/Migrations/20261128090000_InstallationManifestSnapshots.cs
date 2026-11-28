using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Storage boundary only: caller must verify signature and parse the locked trust
// snapshot in the same transaction. No role is granted this function by default.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128090000_InstallationManifestSnapshots")]
public sealed class InstallationManifestSnapshots : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installations DROP CONSTRAINT installations_phase_check;
        ALTER TABLE platform.installations ADD CONSTRAINT installations_phase_check CHECK (phase IN ('pending_manifest','awaiting_egress_consent','fetching_schemas','failed','uninstalled'));
        CREATE TABLE platform.installation_manifest_snapshots (
          tenant_id uuid NOT NULL, installation_id uuid NOT NULL, manifest_bytes bytea NOT NULL CHECK(octet_length(manifest_bytes) BETWEEN 1 AND 262144),
          manifest_hash text NOT NULL CHECK(manifest_hash ~ '^[a-f0-9]{64}$'), module_id text NOT NULL, version text NOT NULL,
          requested_scopes text[] NOT NULL, requested_origins text[] NOT NULL, schema_origins text[] NOT NULL, trust_revision bigint NOT NULL CHECK(trust_revision>0),
          PRIMARY KEY(tenant_id,installation_id), FOREIGN KEY(tenant_id,installation_id) REFERENCES platform.installations(tenant_id,id) ON DELETE RESTRICT
        );
        ALTER TABLE platform.installation_manifest_snapshots ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_manifest_snapshots FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_manifest_snapshots_tenant ON platform.installation_manifest_snapshots
          USING (tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_manifest_snapshots FROM PUBLIC;
        CREATE FUNCTION platform.store_installation_manifest(p_tenant uuid,p_work uuid,p_token bigint,p_trust bigint,p_bytes bytea,
          p_module text,p_version text,p_hash text,p_scopes text[],p_origins text[],p_schema_origins text[])
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_installation uuid; v_issuer text; v_subject text; v_current bigint;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'manifest store requires read committed isolation'; END IF;
          IF p_tenant IS NULL OR p_work IS NULL OR p_token IS NULL OR p_trust IS NULL OR p_bytes IS NULL OR octet_length(p_bytes) NOT BETWEEN 1 AND 262144
            OR p_module IS NULL OR p_version IS NULL OR p_hash IS NULL OR p_hash <> encode(sha256(p_bytes),'hex')
            OR p_scopes IS NULL OR p_origins IS NULL OR p_schema_origins IS NULL
            OR cardinality(p_scopes)>1024 OR cardinality(p_origins)>1024 OR cardinality(p_schema_origins)>1024
            OR array_position(p_scopes,NULL) IS NOT NULL OR array_position(p_origins,NULL) IS NOT NULL OR array_position(p_schema_origins,NULL) IS NOT NULL
            OR NOT (p_schema_origins <@ p_origins) THEN RETURN false; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT i.id,i.actor_issuer,i.actor_subject INTO v_installation,v_issuer,v_subject
            FROM platform.installations i JOIN platform.installation_work w ON w.tenant_id=i.tenant_id AND w.installation_id=i.id
           WHERE w.tenant_id=p_tenant AND w.id=p_work;
          IF NOT FOUND OR NOT platform.lock_active_membership(v_issuer,v_subject,p_tenant) OR NOT platform.lock_verified_staff(v_issuer,v_subject)
            OR NOT EXISTS (SELECT FROM platform.memberships m WHERE m.tenant_id=p_tenant AND m.issuer=v_issuer AND m.subject=v_subject AND m.status='active' AND m.role IN ('owner','admin')) THEN RETURN false; END IF;
          SELECT h.revision INTO v_current FROM platform.installation_trust_head h WHERE h.singleton AND h.snapshot IS NOT NULL FOR SHARE;
          IF NOT FOUND OR v_current<>p_trust THEN RETURN false; END IF;
          PERFORM i.id FROM platform.installations i WHERE i.tenant_id=p_tenant AND i.id=v_installation AND i.phase='pending_manifest'
            AND i.actor_issuer=v_issuer AND i.actor_subject=v_subject FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.id=p_work AND w.installation_id=v_installation
            AND w.state='leased' AND w.claim_token=p_token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          INSERT INTO platform.installation_manifest_snapshots(tenant_id,installation_id,manifest_bytes,manifest_hash,module_id,version,requested_scopes,requested_origins,schema_origins,trust_revision)
            VALUES(p_tenant,v_installation,p_bytes,p_hash,p_module,p_version,p_scopes,p_origins,p_schema_origins,p_trust);
          UPDATE platform.installations SET phase=CASE WHEN cardinality(p_schema_origins)>0 THEN 'awaiting_egress_consent' ELSE 'fetching_schemas' END, revision=revision+1
            WHERE tenant_id=p_tenant AND id=v_installation;
          UPDATE platform.installation_work SET state='pending',lease_until=NULL WHERE tenant_id=p_tenant AND id=p_work;
          RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION platform.store_installation_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[]) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'manifest downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_work,platform.installation_manifest_snapshots IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_manifest_snapshots) OR EXISTS(SELECT FROM platform.installations WHERE phase IN ('awaiting_egress_consent','fetching_schemas')) THEN
              RAISE EXCEPTION 'installation manifest exists; use a forward fix';
            END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.store_installation_manifest(uuid,uuid,bigint,bigint,bytea,text,text,text,text[],text[],text[]);
        DROP TABLE platform.installation_manifest_snapshots;
        ALTER TABLE platform.installations DROP CONSTRAINT installations_phase_check;
        ALTER TABLE platform.installations ADD CONSTRAINT installations_phase_check CHECK(phase IN ('pending_manifest','failed','uninstalled'));
        """);
}
