using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128390000_InstallationApprovalIdentity")]
public sealed class InstallationApprovalIdentity : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'approval identity upgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_manifest_snapshots,platform.installation_schema_snapshots,platform.installation_approvals IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE platform.installations ADD COLUMN active_approval_revision bigint;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            UPDATE platform.installations i SET active_approval_revision=a.approval_revision
              FROM platform.installation_approvals a,platform.installation_manifest_snapshots s
              WHERE i.tenant_id=t.id AND i.phase='activating' AND a.tenant_id=i.tenant_id AND a.installation_id=i.id AND a.approval_revision=i.revision-1
                AND s.tenant_id=i.tenant_id AND s.installation_id=i.id AND s.schemas_verified AND a.manifest_hash=s.manifest_hash
                AND (SELECT count(DISTINCT x) FROM unnest(a.schema_hashes) x)=cardinality(a.schema_hashes)
                AND (SELECT count(DISTINCT x) FROM unnest(a.granted_scopes) x)=cardinality(a.granted_scopes)
                AND (SELECT count(DISTINCT x) FROM unnest(a.approved_origins) x)=cardinality(a.approved_origins)
                AND a.granted_scopes <@ s.requested_scopes AND a.approved_origins <@ s.requested_origins AND s.schema_origins <@ a.approved_origins
                AND a.schema_hashes @> ARRAY(SELECT DISTINCT x.sha256 FROM platform.installation_schema_snapshots x WHERE x.tenant_id=i.tenant_id AND x.installation_id=i.id)
                AND a.schema_hashes <@ ARRAY(SELECT DISTINCT x.sha256 FROM platform.installation_schema_snapshots x WHERE x.tenant_id=i.tenant_id AND x.installation_id=i.id);
          END LOOP;
        END $b$;
        ALTER TABLE platform.installations ADD CONSTRAINT installations_active_approval_fk
          FOREIGN KEY(tenant_id,id,active_approval_revision) REFERENCES platform.installation_approvals(tenant_id,installation_id,approval_revision) ON DELETE RESTRICT;
        CREATE FUNCTION platform.bind_installation_approval() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          UPDATE platform.installations SET active_approval_revision=NEW.approval_revision WHERE tenant_id=NEW.tenant_id AND id=NEW.installation_id;
          IF NOT FOUND THEN RAISE EXCEPTION 'installation approval binding unavailable'; END IF;
          RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION platform.bind_installation_approval() FROM PUBLIC;
        CREATE TRIGGER bind_installation_approval AFTER INSERT ON platform.installation_approvals FOR EACH ROW EXECUTE FUNCTION platform.bind_installation_approval();
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'approval identity downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_approvals IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations) OR EXISTS(SELECT FROM platform.installation_approvals) THEN RAISE EXCEPTION 'installation approval data exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP TRIGGER bind_installation_approval ON platform.installation_approvals;
        DROP FUNCTION platform.bind_installation_approval();
        ALTER TABLE platform.installations DROP CONSTRAINT installations_active_approval_fk;
        ALTER TABLE platform.installations DROP COLUMN active_approval_revision;
        """);
}
