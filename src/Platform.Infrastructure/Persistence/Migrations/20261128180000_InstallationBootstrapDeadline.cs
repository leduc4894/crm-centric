using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Untrusted caller must not receive this grant. This reports only remaining
// permit time; it does not validate DNS/IP or authorize a socket.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128180000_InstallationBootstrapDeadline")]
public sealed class InstallationBootstrapDeadline : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.consume_installation_bootstrap_with_lifetime(p_tenant uuid,p_permit uuid,p_work uuid,p_token bigint,p_kind text,p_destination text,p_correlation uuid)
        RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE remaining bigint;
        BEGIN
          IF NOT platform.consume_installation_bootstrap_permit(p_tenant,p_permit,p_work,p_token,p_kind,p_destination,p_correlation) THEN RETURN NULL; END IF;
          SELECT floor(extract(epoch FROM (p.expires_at-clock_timestamp()))*1000000)::bigint INTO remaining
            FROM platform.installation_bootstrap_permits p WHERE p.tenant_id=p_tenant AND p.id=p_permit;
          IF remaining IS NULL OR remaining<=0 OR remaining>5000000 THEN RETURN NULL; END IF;
          RETURN remaining;
        END $f$;
        REVOKE ALL ON FUNCTION platform.consume_installation_bootstrap_with_lifetime(uuid,uuid,uuid,bigint,text,text,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP FUNCTION platform.consume_installation_bootstrap_with_lifetime(uuid,uuid,uuid,bigint,text,text,uuid);");
}
