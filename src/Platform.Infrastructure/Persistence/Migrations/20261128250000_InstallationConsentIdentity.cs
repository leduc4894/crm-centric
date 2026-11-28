using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128250000_InstallationConsentIdentity")]
public sealed class InstallationConsentIdentity : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'consent identity upgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_manifest_snapshots,platform.installation_egress_consents IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE platform.installations ADD COLUMN active_consent_revision bigint;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            UPDATE platform.installations i SET active_consent_revision=c.consent_revision
              FROM platform.installation_egress_consents c,platform.installation_manifest_snapshots s
              WHERE i.tenant_id=t.id AND i.phase='fetching_schemas' AND c.tenant_id=i.tenant_id AND c.installation_id=i.id
                AND s.tenant_id=i.tenant_id AND s.installation_id=i.id AND c.consent_revision=i.revision-1
                AND c.manifest_hash=s.manifest_hash AND cardinality(c.approved_origins)=cardinality(s.schema_origins)
                AND c.approved_origins @> s.schema_origins AND c.approved_origins <@ s.schema_origins;
          END LOOP;
        END $b$;
        ALTER TABLE platform.installations ADD CONSTRAINT installations_active_consent_fk
          FOREIGN KEY(tenant_id,id,active_consent_revision) REFERENCES platform.installation_egress_consents(tenant_id,installation_id,consent_revision) ON DELETE RESTRICT;
        CREATE FUNCTION platform.bind_installation_egress_consent() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          UPDATE platform.installations SET active_consent_revision=NEW.consent_revision WHERE tenant_id=NEW.tenant_id AND id=NEW.installation_id;
          IF NOT FOUND THEN RAISE EXCEPTION 'installation consent binding unavailable'; END IF;
          RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION platform.bind_installation_egress_consent() FROM PUBLIC;
        CREATE TRIGGER bind_installation_egress_consent AFTER INSERT ON platform.installation_egress_consents FOR EACH ROW EXECUTE FUNCTION platform.bind_installation_egress_consent();
        DO $b$ DECLARE definition text; updated text; BEGIN
          SELECT pg_get_functiondef('platform.get_installation_schema_candidate(uuid,uuid,bigint)'::regprocedure) INTO definition;
          updated:=replace(definition,'c.consent_revision=i.revision-1','c.consent_revision=i.active_consent_revision');
          IF updated=definition THEN RAISE EXCEPTION 'schema candidate function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'consent identity downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_egress_consents IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; definition text; updated text; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations WHERE active_consent_revision IS NOT NULL) THEN RAISE EXCEPTION 'active consent exists; use a forward fix'; END IF;
          END LOOP;
          SELECT pg_get_functiondef('platform.get_installation_schema_candidate(uuid,uuid,bigint)'::regprocedure) INTO definition;
          updated:=replace(definition,'c.consent_revision=i.active_consent_revision','c.consent_revision=i.revision-1');
          IF updated=definition THEN RAISE EXCEPTION 'schema candidate function unexpected'; END IF;
          EXECUTE updated;
        END $b$;
        DROP TRIGGER bind_installation_egress_consent ON platform.installation_egress_consents;
        DROP FUNCTION platform.bind_installation_egress_consent();
        ALTER TABLE platform.installations DROP CONSTRAINT installations_active_consent_fk;
        ALTER TABLE platform.installations DROP COLUMN active_consent_revision;
        """);
}
