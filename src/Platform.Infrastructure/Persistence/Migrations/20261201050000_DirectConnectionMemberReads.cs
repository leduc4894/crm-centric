using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201050000_DirectConnectionMemberReads")]
public sealed class DirectConnectionMemberReads : Migration
{
    // Replacing the function preserves its owner and execute grants on existing databases.
    protected override void Up(MigrationBuilder migrations) => migrations.Sql(ReadFunction(""));

    protected override void Down(MigrationBuilder migrations) => migrations.Sql(ReadFunction("""
        OR NOT EXISTS (SELECT FROM platform.memberships m WHERE m.tenant_id=t AND m.issuer=iss
            AND m.subject=sub AND m.status='active' AND m.role IN ('owner','admin'))
        """));

    private static string ReadFunction(string roleRestriction) => $$"""
        CREATE OR REPLACE FUNCTION platform.read_direct_connection(t uuid,i uuid,iss text,sub text)
        RETURNS TABLE(name text,base_url text,state text,version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid
                OR NOT platform.lock_active_membership(iss,sub,t) OR NOT platform.lock_verified_staff(iss,sub)
                {{roleRestriction}} THEN
                RAISE insufficient_privilege;
            END IF;
            RETURN QUERY SELECT d.name,d.base_url,d.state,d.version FROM integration.direct_connections d
                WHERE (d.tenant_id,d.id)=(t,i);
        END $f$;
        """;
}
