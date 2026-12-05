using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201087400_DirectActionGrantAdmission")]
public sealed class DirectActionGrantAdmission : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE OR REPLACE FUNCTION integration.pin_direct_action_grant() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          SELECT g.revision INTO NEW.action_grant_revision FROM integration.direct_action_grants g
            WHERE (g.tenant_id,g.connection_id,g.catalog_version,g.active)=(NEW.tenant_id,NEW.connection_id,NEW.catalog_version,true) FOR SHARE;
          IF NOT FOUND THEN RAISE EXCEPTION 'DIRECT_ACTION_GRANT_REQUIRED' USING ERRCODE='23514'; END IF;
          RETURN NEW;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.claim_direct_action(t uuid,worker text,seconds integer)
        RETURNS TABLE(action_id uuid,lease_token uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE conn uuid; claimed integer;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          IF worker IS NULL OR length(worker) NOT BETWEEN 1 AND 128 OR seconds IS NULL OR seconds NOT BETWEEN 1 AND 300 THEN RAISE EXCEPTION 'DIRECT_ACTION_LEASE_ARGUMENT_INVALID' USING ERRCODE='22023'; END IF;
          FOR conn IN SELECT d.id FROM integration.direct_connections d WHERE d.tenant_id=t AND d.state='active' AND EXISTS (
            SELECT FROM integration.direct_action_outbox a JOIN integration.direct_action_grants g ON (g.tenant_id,g.connection_id,g.catalog_version)=(a.tenant_id,a.connection_id,a.catalog_version)
            WHERE (a.tenant_id,a.connection_id,a.connection_version)=(t,d.id,d.version) AND g.active AND g.revision=a.action_grant_revision
              AND (a.state='pending' OR (a.state='leased' AND a.lease_until<=clock_timestamp()))
          ) ORDER BY d.id FOR UPDATE OF d SKIP LOCKED LOOP
            RETURN QUERY WITH next AS (
              SELECT a.id FROM integration.direct_action_outbox a JOIN integration.direct_action_grants g ON (g.tenant_id,g.connection_id,g.catalog_version)=(a.tenant_id,a.connection_id,a.catalog_version)
              WHERE a.tenant_id=t AND a.connection_id=conn AND a.connection_version=(SELECT d.version FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn)) AND g.active AND g.revision=a.action_grant_revision
                AND (a.state='pending' OR (a.state='leased' AND a.lease_until<=clock_timestamp()))
              ORDER BY a.created_at,a.id FOR UPDATE OF a SKIP LOCKED LIMIT 1
            ) UPDATE integration.direct_action_outbox a SET state='leased',lease_token=gen_random_uuid(),lease_until=clock_timestamp()+make_interval(secs=>seconds),lease_worker=worker
              FROM next WHERE (a.tenant_id,a.id)=(t,next.id) RETURNING a.id,a.lease_token;
            GET DIAGNOSTICS claimed = ROW_COUNT;
            IF claimed>0 THEN RETURN; END IF;
          END LOOP;
        END $f$;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox,integration.direct_action_worker_authority,integration.direct_action_grants,integration.direct_action_grant_audit IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_worker_authority NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_grants NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_grant_audit NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS(SELECT FROM integration.direct_action_outbox) OR EXISTS(SELECT FROM integration.direct_action_worker_authority) OR EXISTS(SELECT FROM integration.direct_action_grants) OR EXISTS(SELECT FROM integration.direct_action_grant_audit) OR EXISTS (
            SELECT FROM pg_proc p CROSS JOIN LATERAL aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a
            WHERE p.oid IN ('platform.claim_direct_action(uuid,text,integer)'::regprocedure,'platform.read_direct_action_lease(uuid,uuid,uuid)'::regprocedure,'platform.permit_direct_action(uuid,uuid,uuid)'::regprocedure,'platform.set_direct_action_grant(uuid,uuid,integer,boolean,uuid)'::regprocedure,
              'platform.unchecked_claim_direct_action(uuid,text,integer)'::regprocedure,'platform.unchecked_read_direct_action_lease(uuid,uuid,uuid)'::regprocedure,'platform.unchecked_permit_direct_action(uuid,uuid,uuid)'::regprocedure)
              AND a.grantee<>p.proowner
          ) THEN RAISE EXCEPTION 'DIRECT_ACTION_ADMISSION_ROLLBACK_UNSAFE'; END IF;
        END $f$;
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_worker_authority FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_grants FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_grant_audit FORCE ROW LEVEL SECURITY;
        CREATE OR REPLACE FUNCTION integration.pin_direct_action_grant() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          SELECT g.revision INTO NEW.action_grant_revision FROM integration.direct_action_grants g
            WHERE (g.tenant_id,g.connection_id,g.catalog_version,g.active)=(NEW.tenant_id,NEW.connection_id,NEW.catalog_version,true) FOR SHARE;
          RETURN NEW;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.claim_direct_action(t uuid,worker text,seconds integer)
        RETURNS TABLE(action_id uuid,lease_token uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE conn uuid;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          IF worker IS NULL OR length(worker) NOT BETWEEN 1 AND 128 OR seconds IS NULL OR seconds NOT BETWEEN 1 AND 300 THEN RAISE EXCEPTION 'DIRECT_ACTION_LEASE_ARGUMENT_INVALID' USING ERRCODE='22023'; END IF;
          SELECT d.id INTO conn FROM integration.direct_connections d WHERE d.tenant_id=t AND d.state='active' AND EXISTS (
            SELECT FROM integration.direct_action_outbox a JOIN integration.direct_action_grants g ON (g.tenant_id,g.connection_id,g.catalog_version)=(a.tenant_id,a.connection_id,a.catalog_version)
            WHERE (a.tenant_id,a.connection_id,a.connection_version)=(t,d.id,d.version) AND g.active AND g.revision=a.action_grant_revision
              AND (a.state='pending' OR (a.state='leased' AND a.lease_until<=clock_timestamp()))
          ) ORDER BY d.id FOR UPDATE OF d SKIP LOCKED LIMIT 1;
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY WITH next AS (
            SELECT a.id FROM integration.direct_action_outbox a JOIN integration.direct_action_grants g ON (g.tenant_id,g.connection_id,g.catalog_version)=(a.tenant_id,a.connection_id,a.catalog_version)
            WHERE a.tenant_id=t AND a.connection_id=conn AND a.connection_version=(SELECT d.version FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn)) AND g.active AND g.revision=a.action_grant_revision
              AND (a.state='pending' OR (a.state='leased' AND a.lease_until<=clock_timestamp()))
            ORDER BY a.created_at,a.id FOR UPDATE OF a SKIP LOCKED LIMIT 1
          ) UPDATE integration.direct_action_outbox a SET state='leased',lease_token=gen_random_uuid(),lease_until=clock_timestamp()+make_interval(secs=>seconds),lease_worker=worker
            FROM next WHERE (a.tenant_id,a.id)=(t,next.id) RETURNING a.id,a.lease_token;
        END $f$;
        """);
}
