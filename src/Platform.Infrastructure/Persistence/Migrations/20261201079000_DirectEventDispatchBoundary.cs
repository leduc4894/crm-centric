using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201079000_DirectEventDispatchBoundary")]
public sealed class DirectEventDispatchBoundary : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE FUNCTION platform.dispatch_direct_event_claim(t uuid, worker text, seconds integer)
        RETURNS TABLE(inbox_id uuid,workflow_id uuid,workflow_version integer,lease_token uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE worker_role oid:=to_regrole('crm_direct_event_dispatch'); prior text:=current_setting('crm.tenant_id',true);
        BEGIN
          IF worker_role IS NULL OR NOT pg_has_role(session_user,worker_role,'MEMBER') OR t IS NULL THEN RAISE insufficient_privilege; END IF;
          PERFORM set_config('crm.tenant_id',t::text,true);
          RETURN QUERY SELECT a.inbox_id,a.workflow_id,a.workflow_version,a.lease_token FROM integration.claim_direct_event_work(t,worker,seconds) a;
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true);
        EXCEPTION WHEN OTHERS THEN PERFORM set_config('crm.tenant_id',coalesce(prior,''),true); RAISE;
        END $f$;
        CREATE FUNCTION platform.dispatch_direct_event_payload(t uuid,box uuid,flow uuid,ver integer,token uuid)
        RETURNS TABLE(connection_id uuid,ciphertext text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE worker_role oid:=to_regrole('crm_direct_event_dispatch'); prior text:=current_setting('crm.tenant_id',true);
        BEGIN
          IF worker_role IS NULL OR NOT pg_has_role(session_user,worker_role,'MEMBER') OR t IS NULL THEN RAISE insufficient_privilege; END IF;
          PERFORM set_config('crm.tenant_id',t::text,true);
          RETURN QUERY SELECT a.connection_id,a.ciphertext FROM integration.read_direct_event_lease_payload(t,box,flow,ver,token) a;
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true);
        EXCEPTION WHEN OTHERS THEN PERFORM set_config('crm.tenant_id',coalesce(prior,''),true); RAISE;
        END $f$;
        CREATE FUNCTION platform.dispatch_direct_event_complete(t uuid,box uuid,flow uuid,ver integer,token uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE worker_role oid:=to_regrole('crm_direct_event_dispatch'); prior text:=current_setting('crm.tenant_id',true); completed boolean;
        BEGIN
          IF worker_role IS NULL OR NOT pg_has_role(session_user,worker_role,'MEMBER') OR t IS NULL THEN RAISE insufficient_privilege; END IF;
          PERFORM set_config('crm.tenant_id',t::text,true);
          SELECT integration.complete_direct_event_work(t,box,flow,ver,token) INTO completed;
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true);
          RETURN completed;
        EXCEPTION WHEN OTHERS THEN PERFORM set_config('crm.tenant_id',coalesce(prior,''),true); RAISE;
        END $f$;
        REVOKE ALL ON FUNCTION platform.dispatch_direct_event_claim(uuid,text,integer),
          platform.dispatch_direct_event_payload(uuid,uuid,uuid,integer,uuid),
          platform.dispatch_direct_event_complete(uuid,uuid,uuid,integer,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DROP FUNCTION platform.dispatch_direct_event_claim(uuid,text,integer),
          platform.dispatch_direct_event_payload(uuid,uuid,uuid,integer,uuid),
          platform.dispatch_direct_event_complete(uuid,uuid,uuid,integer,uuid);
        """);
}
