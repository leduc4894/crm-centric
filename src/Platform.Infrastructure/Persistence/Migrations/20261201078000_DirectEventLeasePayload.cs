using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201078000_DirectEventLeasePayload")]
public sealed class DirectEventLeasePayload : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE FUNCTION integration.read_direct_event_lease_payload(t uuid,box uuid,flow uuid,ver integer,token uuid)
        RETURNS TABLE(connection_id uuid,ciphertext text)
        LANGUAGE sql SET search_path=pg_catalog AS $f$
          SELECT i.connection_id,i.ciphertext FROM integration.direct_event_work w
          JOIN integration.direct_event_inbox i ON (i.tenant_id,i.id)=(w.tenant_id,w.inbox_id)
          JOIN integration.direct_connections c ON (c.tenant_id,c.id)=(i.tenant_id,i.connection_id)
          WHERE (w.tenant_id,w.inbox_id,w.workflow_id,w.workflow_version)=(t,box,flow,ver)
            AND w.state='leased' AND w.lease_token=token AND w.lease_until>clock_timestamp()
            AND c.state='active' AND i.ciphertext IS NOT NULL;
        $f$;
        REVOKE ALL ON FUNCTION integration.read_direct_event_lease_payload(uuid,uuid,uuid,integer,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DROP FUNCTION integration.read_direct_event_lease_payload(uuid,uuid,uuid,integer,uuid);
        """);
}
