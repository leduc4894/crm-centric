using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201087800_DirectActionStatus")]
public sealed class DirectActionStatus : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        ALTER TABLE integration.direct_action_outbox ADD COLUMN status_version bigint NOT NULL DEFAULT 1,
          ADD COLUMN status_correlation uuid NOT NULL DEFAULT gen_random_uuid();
        CREATE FUNCTION integration.bump_direct_action_status() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF NEW.state IS DISTINCT FROM OLD.state THEN NEW.status_version=OLD.status_version+1; END IF;
          RETURN NEW;
        END $f$;
        CREATE TRIGGER bump_direct_action_status BEFORE UPDATE ON integration.direct_action_outbox FOR EACH ROW EXECUTE FUNCTION integration.bump_direct_action_status();
        REVOKE ALL ON FUNCTION integration.bump_direct_action_status() FROM PUBLIC;
        CREATE FUNCTION platform.read_direct_action_status(t uuid,action uuid,iss text,sub text)
        RETURNS TABLE(id uuid,state text,attempt_count bigint,reason_token text,correlation uuid,version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          RETURN QUERY SELECT a.id,a.state,(SELECT count(*) FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(a.tenant_id,a.id)),
            CASE a.state WHEN 'outcome_unknown' THEN 'DIRECT_ACTION_OUTCOME_UNKNOWN' WHEN 'terminal_failed' THEN 'DIRECT_ACTION_TERMINAL_FAILURE' ELSE 'OK' END,
            COALESCE((SELECT p.correlation_id FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(a.tenant_id,a.id) AND p.correlation_id IS NOT NULL ORDER BY p.attempt DESC LIMIT 1),a.status_correlation),a.status_version
            FROM integration.direct_action_outbox a WHERE (a.tenant_id,a.id)=(t,action);
        END $f$;
        REVOKE ALL ON FUNCTION platform.read_direct_action_status(uuid,uuid,text,text) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.direct_action_outbox) OR EXISTS (
          SELECT FROM pg_proc p CROSS JOIN LATERAL aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a
            WHERE p.oid='platform.read_direct_action_status(uuid,uuid,text,text)'::regprocedure AND a.grantee<>p.proowner
        ) THEN RAISE EXCEPTION 'DIRECT_ACTION_STATUS_ROLLBACK_UNSAFE'; END IF; END $f$;
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.read_direct_action_status(uuid,uuid,text,text);
        DROP TRIGGER bump_direct_action_status ON integration.direct_action_outbox;
        DROP FUNCTION integration.bump_direct_action_status();
        ALTER TABLE integration.direct_action_outbox DROP COLUMN status_version,DROP COLUMN status_correlation;
        """);
}
