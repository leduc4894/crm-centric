using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128740000_InstallationDisableDiscovery")]
public sealed class InstallationDisableDiscovery : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.list_installation_disable_tenants(p_after uuid,p_limit integer)
        RETURNS TABLE(tenant_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF p_limit IS NULL OR p_limit<1 OR p_limit>100 THEN RAISE EXCEPTION 'invalid disable tenant batch'; END IF;
          RETURN QUERY SELECT t.id FROM platform.tenants t WHERE p_after IS NULL OR t.id>p_after ORDER BY t.id LIMIT p_limit;
        END $f$;
        CREATE FUNCTION platform.peek_installation_disable(p_tenant uuid)
        RETURNS TABLE(installation_id uuid,requested_revision bigint) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF p_tenant IS NULL THEN RETURN; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          RETURN QUERY SELECT d.installation_id,d.requested_revision FROM platform.installation_disable_intents d
            JOIN platform.installations i ON i.tenant_id=d.tenant_id AND i.id=d.installation_id
            JOIN platform.installation_issuer_bindings b ON b.tenant_id=d.tenant_id AND b.installation_id=d.installation_id AND b.approval_revision=d.approval_revision AND b.generation_id=d.generation_id
            JOIN platform.installation_credential_intents c ON c.tenant_id=d.tenant_id AND c.installation_id=d.installation_id AND c.approval_revision=d.approval_revision AND c.generation_id=d.generation_id
            WHERE d.tenant_id=p_tenant AND d.attempt<12 AND (d.state='pending' OR (d.state='revoking' AND d.lease_until<=clock_timestamp()))
              AND i.phase='disabled' AND i.revision>1 AND i.revision-1=d.requested_revision AND i.active_approval_revision=d.approval_revision AND i.active_generation_id=d.generation_id
              AND c.state IN ('stored','vault_retiring','vault_retired') AND c.vault_version=1
            ORDER BY d.updated_at,d.operation_id LIMIT 1;
        END $f$;
        REVOKE ALL ON FUNCTION platform.list_installation_disable_tenants(uuid,integer),platform.peek_installation_disable(uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION platform.peek_installation_disable(uuid);
        DROP FUNCTION platform.list_installation_disable_tenants(uuid,integer);
        """);
}
