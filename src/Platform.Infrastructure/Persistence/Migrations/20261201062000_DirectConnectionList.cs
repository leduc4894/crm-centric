using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201062000_DirectConnectionList")]
public sealed class DirectConnectionList : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE FUNCTION platform.list_direct_connections(t uuid, cursor_id uuid, page_size integer, iss text, sub text)
        RETURNS TABLE(id uuid, name text, base_url text, state text, version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid
                OR NOT platform.lock_active_membership(iss,sub,t) OR NOT platform.lock_verified_staff(iss,sub)
                OR page_size IS NULL OR page_size < 1 OR page_size > 101 THEN
                RAISE insufficient_privilege;
            END IF;
            RETURN QUERY SELECT d.id,d.name,d.base_url,d.state,d.version FROM integration.direct_connections d
                WHERE d.tenant_id=t AND (cursor_id IS NULL OR d.id > cursor_id)
                ORDER BY d.id LIMIT page_size;
        END $f$;
        REVOKE ALL ON FUNCTION platform.list_direct_connections(uuid,uuid,integer,text,text) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("DROP FUNCTION platform.list_direct_connections(uuid,uuid,integer,text,text);");
}
