using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Platform.Infrastructure.Persistence.Migrations;
[DbContext(typeof(PlatformDbContext))]
[Migration("20261201087200_DirectActionLeaseRead")]
public sealed class DirectActionLeaseRead : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE FUNCTION platform.read_direct_action_lease(t uuid, action uuid, lease uuid)
        RETURNS TABLE(connection_id uuid,catalog_version integer,origin text,method text,path text,ciphertext text,payload_hash bytea,credential_reference uuid,delivery_guarantee text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          RETURN QUERY SELECT a.connection_id,a.catalog_version,a.origin,a.method,a.path,a.ciphertext,a.payload_hash,a.credential_reference,a.delivery_guarantee
            FROM integration.direct_action_outbox a WHERE (a.tenant_id,a.id,a.state,a.lease_token)=(t,action,'leased',lease)
              AND a.lease_until>clock_timestamp() AND a.ciphertext IS NOT NULL;
        END $f$;
        REVOKE ALL ON FUNCTION platform.read_direct_action_lease(uuid,uuid,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.direct_action_outbox) THEN
          RAISE EXCEPTION 'DIRECT_ACTION_LEASE_ROLLBACK_UNSAFE'; END IF; END $f$;
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.read_direct_action_lease(uuid,uuid,uuid);
        """);
}
