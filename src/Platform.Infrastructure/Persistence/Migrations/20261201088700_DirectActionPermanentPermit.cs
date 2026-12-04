using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Platform.Infrastructure.Persistence.Migrations;
[DbContext(typeof(PlatformDbContext))]
[Migration("20261201088700_DirectActionPermanentPermit")]
public sealed class DirectActionPermanentPermit : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE OR REPLACE FUNCTION platform.permit_direct_action(t uuid,action uuid,lease uuid)
        RETURNS TABLE(status text,permit_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE conn uuid; a integration.direct_action_outbox%ROWTYPE; g integration.direct_action_grants%ROWTYPE; first_permit timestamptz; attempt_count integer;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          SELECT x.connection_id INTO conn FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action);
          IF NOT FOUND THEN RETURN QUERY SELECT 'unavailable'::text,NULL::uuid; RETURN; END IF;
          PERFORM 1 FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          IF a.permanent_dedup_v1 THEN RETURN QUERY SELECT 'capability_required'::text,NULL::uuid; RETURN; END IF;
          SELECT * INTO g FROM integration.direct_action_grants x WHERE (x.tenant_id,x.connection_id,x.catalog_version)=(t,conn,a.catalog_version) FOR SHARE;
          IF NOT FOUND OR NOT g.active OR a.action_grant_revision IS NULL OR a.action_grant_revision<>g.revision THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          IF a.state='leased' AND a.lease_token=lease AND a.lease_until>clock_timestamp() THEN
            SELECT min(p.created_at),count(*) INTO first_permit,attempt_count FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action);
            IF attempt_count>0 AND (attempt_count>=5 OR clock_timestamp()+interval '10 seconds'>first_permit+make_interval(secs=>CASE WHEN a.delivery_guarantee='receiver_idempotent' THEN least(86400,a.dedup_retention_seconds) ELSE 86400 END)) THEN
              UPDATE integration.direct_action_outbox x SET state='outcome_unknown',lease_token=NULL,lease_until=NULL,lease_worker=NULL WHERE (x.tenant_id,x.id)=(t,action);
              RETURN QUERY SELECT 'expired'::text,NULL::uuid; RETURN;
            END IF;
          END IF;
          IF a.state='leased' AND a.lease_token=lease AND a.lease_until>clock_timestamp() AND EXISTS(
            SELECT FROM integration.direct_action_attempt prior WHERE (prior.tenant_id,prior.action_id)=(t,action)
          ) THEN
            UPDATE integration.direct_action_outbox x SET state='outcome_unknown',lease_token=NULL,lease_until=NULL,lease_worker=NULL,status_correlation=gen_random_uuid() WHERE (x.tenant_id,x.id)=(t,action);
            RETURN QUERY SELECT 'fencing_required'::text,NULL::uuid; RETURN;
          END IF;
          RETURN QUERY SELECT * FROM platform.unchecked_permit_direct_action(t,action,lease);
        END $f$;
        CREATE FUNCTION platform.permit_direct_action_permanent_v1(t uuid,action uuid,lease uuid)
        RETURNS TABLE(status text,permit_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE conn uuid; a integration.direct_action_outbox%ROWTYPE; g integration.direct_action_grants%ROWTYPE; first_permit timestamptz; attempt_count integer;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          SELECT x.connection_id INTO conn FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action);
          IF NOT FOUND THEN RETURN QUERY SELECT 'unavailable'::text,NULL::uuid; RETURN; END IF;
          PERFORM 1 FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          IF NOT a.permanent_dedup_v1 THEN RETURN QUERY SELECT 'capability_required'::text,NULL::uuid; RETURN; END IF;
          SELECT * INTO g FROM integration.direct_action_grants x WHERE (x.tenant_id,x.connection_id,x.catalog_version)=(t,conn,a.catalog_version) FOR SHARE;
          IF NOT FOUND OR NOT g.active OR a.action_grant_revision IS NULL OR a.action_grant_revision<>g.revision THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          IF a.state='leased' AND a.lease_token=lease AND a.lease_until>clock_timestamp() THEN
            SELECT min(p.created_at),count(*) INTO first_permit,attempt_count FROM integration.direct_action_attempt p WHERE (p.tenant_id,p.action_id)=(t,action);
            IF attempt_count>0 AND (attempt_count>=5 OR clock_timestamp()+interval '10 seconds'>first_permit+make_interval(secs=>CASE WHEN a.delivery_guarantee='receiver_idempotent' THEN least(86400,a.dedup_retention_seconds) ELSE 86400 END)) THEN
              UPDATE integration.direct_action_outbox x SET state='outcome_unknown',lease_token=NULL,lease_until=NULL,lease_worker=NULL WHERE (x.tenant_id,x.id)=(t,action);
              RETURN QUERY SELECT 'expired'::text,NULL::uuid; RETURN;
            END IF;
          END IF;
          IF a.state='leased' AND a.lease_token=lease AND a.lease_until>clock_timestamp() AND EXISTS(
            SELECT FROM integration.direct_action_attempt prior WHERE (prior.tenant_id,prior.action_id)=(t,action)
          ) THEN
            UPDATE integration.direct_action_outbox x SET state='outcome_unknown',lease_token=NULL,lease_until=NULL,lease_worker=NULL,status_correlation=gen_random_uuid() WHERE (x.tenant_id,x.id)=(t,action);
            RETURN QUERY SELECT 'fencing_required'::text,NULL::uuid; RETURN;
          END IF;
          RETURN QUERY SELECT * FROM platform.unchecked_permit_direct_action(t,action,lease);
        END $f$;
        REVOKE ALL ON FUNCTION platform.permit_direct_action_permanent_v1(uuid,uuid,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DO $f$ BEGIN RAISE EXCEPTION 'DIRECT_ACTION_PERMANENT_PERMIT_ROLLBACK_UNSAFE'; END $f$;
        """);
}
