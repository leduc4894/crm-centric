using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Ungranted source boundary. A returned URL is not authority to connect.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128230000_InstallationWorkSource")]
public sealed class InstallationWorkSource : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.get_installation_work_source(p_tenant uuid,p_work uuid,p_token bigint)
        RETURNS TABLE(manifest_url text,correlation_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_id uuid;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'work source requires read committed'; END IF;
          IF p_tenant IS NULL OR p_work IS NULL OR p_token IS NULL OR NOT platform.lock_installation_actor(p_tenant,p_work) THEN RETURN; END IF;
          SELECT i.id INTO v_id FROM platform.installations i JOIN platform.installation_work w
            ON w.tenant_id=i.tenant_id AND w.installation_id=i.id
            WHERE w.tenant_id=p_tenant AND w.id=p_work AND i.phase='pending_manifest'
              AND i.created_at>clock_timestamp()-interval '24 hours' FOR UPDATE OF i;
          IF NOT FOUND THEN RETURN; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.id=p_work
            AND w.installation_id=v_id AND w.state='leased' AND w.claim_token=p_token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY SELECT i.manifest_url,i.correlation_id FROM platform.installations i WHERE i.tenant_id=p_tenant AND i.id=v_id;
        END $f$;
        REVOKE ALL ON FUNCTION platform.get_installation_work_source(uuid,uuid,bigint) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP FUNCTION platform.get_installation_work_source(uuid,uuid,bigint);");
}
