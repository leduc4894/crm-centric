using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201073000_DirectInboxProbe")]
public sealed class DirectInboxProbe : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        -- Internal transaction-scoped read. No app/PUBLIC grant: the caller still
        -- must authenticate the signed request before using server-owned tenant ID.
        CREATE FUNCTION integration.probe_direct_inbox(t uuid,conn uuid,reference uuid,credential_version bigint,
          digest bytea,body_digest bytea,schema_ver integer)
        RETURNS TABLE(status text,inbox_id uuid,catalog_source text,catalog_type text,email_pointer text,data_schema jsonb)
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE existing integration.direct_event_inbox%ROWTYPE;
        BEGIN
          IF NOT integration.lock_direct_inbox_authority(t,conn,reference,credential_version) THEN
            RETURN QUERY SELECT 'inactive'::text,NULL::uuid,NULL::text,NULL::text,NULL::text,NULL::jsonb; RETURN;
          END IF;
          SELECT * INTO existing FROM integration.direct_event_inbox i
            WHERE (i.tenant_id,i.connection_id,i.identity_digest)=(t,conn,digest);
          IF FOUND THEN
            RETURN QUERY SELECT CASE WHEN existing.body_hash=body_digest AND existing.schema_version=schema_ver
              THEN 'duplicate'::text ELSE 'conflict'::text END,existing.id,NULL::text,NULL::text,NULL::text,NULL::jsonb; RETURN;
          END IF;
          IF NOT EXISTS(SELECT FROM integration.direct_event_subscription_revision r WHERE (r.tenant_id,r.connection_id)=(t,conn)) THEN
            RETURN QUERY SELECT 'unavailable'::text,NULL::uuid,NULL::text,NULL::text,NULL::text,NULL::jsonb; RETURN;
          END IF;
          RETURN QUERY SELECT 'new'::text,NULL::uuid,c.source,c.event_type,c.email_pointer,c.data_schema
            FROM integration.direct_event_catalog c WHERE (c.tenant_id,c.connection_id,c.schema_version,c.active)=(t,conn,schema_ver,true);
          IF NOT FOUND THEN RETURN QUERY SELECT 'scope_denied'::text,NULL::uuid,NULL::text,NULL::text,NULL::text,NULL::jsonb; END IF;
        END $f$;
        REVOKE ALL ON FUNCTION integration.probe_direct_inbox(uuid,uuid,uuid,bigint,bytea,bytea,integer) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DROP FUNCTION integration.probe_direct_inbox(uuid,uuid,uuid,bigint,bytea,bytea,integer);
        """);
}
