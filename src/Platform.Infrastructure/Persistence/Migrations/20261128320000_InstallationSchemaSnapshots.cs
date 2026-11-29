using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Ungranted storage boundary. Signed metadata and the complete schema graph
// must be reverified by a trusted caller in the same transaction.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128320000_InstallationSchemaSnapshots")]
public sealed class InstallationSchemaSnapshots : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installations DROP CONSTRAINT installations_phase_check;
        ALTER TABLE platform.installations ADD CONSTRAINT installations_phase_check CHECK (phase IN ('pending_manifest','awaiting_egress_consent','fetching_schemas','pending_approval','failed','uninstalled'));
        ALTER TABLE platform.installation_manifest_snapshots ADD COLUMN schemas_verified boolean NOT NULL DEFAULT false;
        CREATE TABLE platform.installation_schema_snapshots (
          tenant_id uuid NOT NULL,installation_id uuid NOT NULL,ordinal integer NOT NULL CHECK(ordinal>=0),
          uri text NOT NULL,version text NOT NULL,sha256 text NOT NULL CHECK(sha256 ~ '^[a-f0-9]{64}$'),
          bytes bytea NOT NULL CHECK(octet_length(bytes)<=65536 AND sha256=encode(sha256(bytes),'hex')),
          PRIMARY KEY(tenant_id,installation_id,ordinal),
          FOREIGN KEY(tenant_id,installation_id) REFERENCES platform.installation_manifest_snapshots(tenant_id,installation_id) ON DELETE RESTRICT
        );
        ALTER TABLE platform.installation_schema_snapshots ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_schema_snapshots FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_schema_snapshots_tenant ON platform.installation_schema_snapshots
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_schema_snapshots FROM PUBLIC;
        CREATE FUNCTION platform.store_installation_schemas(p_tenant uuid,p_work uuid,p_token bigint,p_hash text,p_trust bigint,p_uris text[],p_versions text[],p_origins text[],p_bytes bytea[])
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_hash text; v_trust bigint; v_installation uuid; v_allowed text[]; n integer; idx integer;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'schema store requires read committed'; END IF;
          IF p_tenant IS NULL OR p_work IS NULL OR p_token IS NULL OR p_hash IS NULL OR p_trust IS NULL OR p_uris IS NULL OR p_versions IS NULL OR p_origins IS NULL OR p_bytes IS NULL THEN RETURN false; END IF;
          n:=cardinality(p_uris);
          IF n>1024 OR cardinality(p_versions)<>n OR cardinality(p_bytes)<>n OR array_position(p_uris,NULL) IS NOT NULL OR array_position(p_versions,NULL) IS NOT NULL OR array_position(p_origins,NULL) IS NOT NULL OR array_position(p_bytes,NULL) IS NOT NULL THEN RETURN false; END IF;
          IF EXISTS(SELECT FROM unnest(p_bytes) b WHERE octet_length(b)>65536) THEN RETURN false; END IF;
          SELECT c.manifest_hash,c.trust_revision INTO v_hash,v_trust FROM platform.get_installation_schema_candidate(p_tenant,p_work,p_token) c;
          IF NOT FOUND OR v_hash<>p_hash OR v_trust<>p_trust THEN RETURN false; END IF;
          SELECT h.allowed_origins INTO v_allowed FROM platform.installation_egress_policy_head h WHERE h.singleton AND h.allowed_origins IS NOT NULL;
          IF NOT FOUND OR NOT (p_origins <@ v_allowed) THEN RETURN false; END IF;
          SELECT w.installation_id INTO v_installation FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.id=p_work;
          IF NOT FOUND THEN RETURN false; END IF;
          IF EXISTS(SELECT FROM platform.installation_manifest_snapshots s WHERE s.tenant_id=p_tenant AND s.installation_id=v_installation AND s.schemas_verified) THEN RETURN false; END IF;
          FOR idx IN 1..n LOOP
            INSERT INTO platform.installation_schema_snapshots(tenant_id,installation_id,ordinal,uri,version,sha256,bytes)
              VALUES(p_tenant,v_installation,idx-1,p_uris[idx],p_versions[idx],encode(sha256(p_bytes[idx]),'hex'),p_bytes[idx]);
          END LOOP;
          UPDATE platform.installation_manifest_snapshots SET schemas_verified=true WHERE tenant_id=p_tenant AND installation_id=v_installation;
          UPDATE platform.installations SET phase='pending_approval',revision=revision+1 WHERE tenant_id=p_tenant AND id=v_installation;
          UPDATE platform.installation_work SET state='completed',lease_until=NULL WHERE tenant_id=p_tenant AND id=p_work;
          RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION platform.store_installation_schemas(uuid,uuid,bigint,text,bigint,text[],text[],text[],bytea[]) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'schema snapshot downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_manifest_snapshots,platform.installation_schema_snapshots IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_schema_snapshots) OR EXISTS(SELECT FROM platform.installation_manifest_snapshots WHERE schemas_verified) OR EXISTS(SELECT FROM platform.installations WHERE phase='pending_approval') THEN RAISE EXCEPTION 'schema snapshot exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.store_installation_schemas(uuid,uuid,bigint,text,bigint,text[],text[],text[],bytea[]);
        DROP TABLE platform.installation_schema_snapshots;
        ALTER TABLE platform.installation_manifest_snapshots DROP COLUMN schemas_verified;
        ALTER TABLE platform.installations DROP CONSTRAINT installations_phase_check;
        ALTER TABLE platform.installations ADD CONSTRAINT installations_phase_check CHECK (phase IN ('pending_manifest','awaiting_egress_consent','fetching_schemas','failed','uninstalled'));
        """);
}
