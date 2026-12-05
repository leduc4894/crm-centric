using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201061000_DirectProbeRevocationFence")]
public sealed class DirectProbeRevocationFence : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE FUNCTION integration.fence_direct_probe_revocation() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM pg_advisory_xact_lock(hashtextextended(NEW.tenant_id::text||':'||NEW.connection_id::text,429112));
          RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION integration.fence_direct_probe_revocation() FROM PUBLIC;
        CREATE TRIGGER direct_probe_revocation_fence BEFORE UPDATE OF status
          ON integration.direct_credential_bindings FOR EACH ROW
          EXECUTE FUNCTION integration.fence_direct_probe_revocation();
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DROP TRIGGER direct_probe_revocation_fence ON integration.direct_credential_bindings;
        DROP FUNCTION integration.fence_direct_probe_revocation();
        """);
}
