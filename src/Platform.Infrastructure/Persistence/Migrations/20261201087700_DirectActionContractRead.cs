using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201087700_DirectActionContractRead")]
public sealed class DirectActionContractRead : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE FUNCTION platform.read_direct_action_contract(t uuid,action uuid,lease uuid)
        RETURNS TABLE(input_schema text,output_schema text,completion_guarantee text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          RETURN QUERY SELECT a.input_schema::text,a.output_schema::text,a.completion_guarantee
            FROM integration.direct_action_outbox a WHERE (a.tenant_id,a.id,a.state,a.lease_token)=(t,action,'leased',lease)
            AND a.lease_until>clock_timestamp();
        END $f$;
        REVOKE ALL ON FUNCTION platform.read_direct_action_contract(uuid,uuid,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS(SELECT FROM integration.direct_action_outbox) OR EXISTS (
            SELECT FROM pg_proc p CROSS JOIN LATERAL aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a
            WHERE p.oid='platform.read_direct_action_contract(uuid,uuid,uuid)'::regprocedure AND a.grantee<>p.proowner
          ) THEN RAISE EXCEPTION 'DIRECT_ACTION_CONTRACT_READ_ROLLBACK_UNSAFE'; END IF;
        END $f$;
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.read_direct_action_contract(uuid,uuid,uuid);
        """);
}
