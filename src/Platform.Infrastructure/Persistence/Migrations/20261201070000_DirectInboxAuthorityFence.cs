using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201070000_DirectInboxAuthorityFence")]
public sealed class DirectInboxAuthorityFence : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        -- Internal primitive: no application/PUBLIC grant. It is not an admission API.
        CREATE FUNCTION integration.lock_direct_inbox_authority(t uuid, conn uuid, reference uuid, credential_version bigint)
        RETURNS boolean LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE connection_state text;
        BEGIN
          IF t IS NULL OR conn IS NULL OR reference IS NULL OR credential_version <= 0
             OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN
            RETURN false;
          END IF;
          SELECT d.state INTO connection_state FROM integration.direct_connections d
            WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          IF connection_state IS DISTINCT FROM 'active' THEN RETURN false; END IF;
          RETURN EXISTS (
            SELECT FROM integration.direct_credential_bindings b JOIN integration.direct_credential_operations o
              ON (o.tenant_id,o.connection_id,o.id)=(b.tenant_id,b.connection_id,b.reference_id)
            WHERE (b.tenant_id,b.connection_id,b.reference_id,b.version,b.slot,b.status,o.slot,o.state)
              =(t,conn,reference,credential_version,'inbound-hmac','active','inbound-hmac','published')
          );
        END $f$;
        REVOKE ALL ON FUNCTION integration.lock_direct_inbox_authority(uuid,uuid,uuid,bigint) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DROP FUNCTION integration.lock_direct_inbox_authority(uuid,uuid,uuid,bigint);
        """);
}
