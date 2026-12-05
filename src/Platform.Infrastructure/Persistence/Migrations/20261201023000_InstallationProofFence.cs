using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201023000_InstallationProofFence")]
public sealed class InstallationProofFence : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE OR REPLACE FUNCTION platform.can_stage_manifest(t uuid,i uuid,iss text,sub text)
        RETURNS boolean LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT platform.binding_manager(t,iss,sub) AND EXISTS (SELECT FROM integration.installations
                WHERE tenant_id=t AND id=i AND state NOT IN ('disabled','uninstalled'))
                AND NOT EXISTS (SELECT FROM integration.install_requests WHERE tenant_id=t AND installation_id=i)
        $f$;
        CREATE FUNCTION integration.require_installation_proof() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            IF EXISTS(SELECT FROM integration.install_requests WHERE tenant_id=NEW.tenant_id AND installation_id=NEW.installation_id)
                THEN RAISE EXCEPTION 'INSTALLATION_PROOF_REQUIRED' USING ERRCODE='23514'; END IF;
            RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION integration.require_installation_proof() FROM PUBLIC;
        CREATE TRIGGER require_installation_proof BEFORE INSERT OR UPDATE OF status ON integration.credential_bindings
            FOR EACH ROW WHEN (NEW.status='active') EXECUTE FUNCTION integration.require_installation_proof();
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.install_requests IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.install_requests NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.install_requests) THEN RAISE EXCEPTION 'retain installed proof fence'; END IF;
        END $f$;
        ALTER TABLE integration.install_requests FORCE ROW LEVEL SECURITY;
        DROP TRIGGER require_installation_proof ON integration.credential_bindings;
        DROP FUNCTION integration.require_installation_proof();
        CREATE OR REPLACE FUNCTION platform.can_stage_manifest(t uuid,i uuid,iss text,sub text)
        RETURNS boolean LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT platform.binding_manager(t,iss,sub) AND EXISTS (SELECT FROM integration.installations
                WHERE tenant_id=t AND id=i AND state NOT IN ('disabled','uninstalled'))
        $f$;
        """);
}
