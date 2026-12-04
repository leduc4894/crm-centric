using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201089500_DirectActionList")]
public sealed class DirectActionList : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE FUNCTION platform.list_direct_actions(t uuid, after_id uuid, page_size integer, iss text, sub text)
        RETURNS TABLE(id uuid,state text,attempt_count bigint,reason_token text,correlation uuid,version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          IF page_size IS NULL OR page_size < 1 OR page_size > 101 THEN
            RAISE EXCEPTION 'DIRECT_ACTION_LIST_INVALID' USING ERRCODE='22023';
          END IF;
          RETURN QUERY SELECT s.* FROM (
            SELECT a.id FROM integration.direct_action_outbox a
            WHERE a.tenant_id=t AND (after_id IS NULL OR a.id>after_id)
            ORDER BY a.id LIMIT page_size
          ) x CROSS JOIN LATERAL platform.read_direct_action_status(t,x.id,iss,sub) s ORDER BY s.id;
        END $f$;
        REVOKE ALL ON FUNCTION platform.list_direct_actions(uuid,uuid,integer,text,text) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DO $f$ BEGIN IF EXISTS (
          SELECT FROM pg_proc p CROSS JOIN LATERAL aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a
          WHERE p.oid='platform.list_direct_actions(uuid,uuid,integer,text,text)'::regprocedure AND a.grantee<>p.proowner
        ) THEN RAISE EXCEPTION 'DIRECT_ACTION_LIST_ROLLBACK_UNSAFE'; END IF; END $f$;
        DROP FUNCTION platform.list_direct_actions(uuid,uuid,integer,text,text);
        """);
}
