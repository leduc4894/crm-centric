using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Platform.Infrastructure.Persistence.Migrations;
[DbContext(typeof(PlatformDbContext))]
[Migration("20261201087300_DirectActionAuthority")]
public sealed class DirectActionAuthority : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE TABLE integration.direct_action_worker_authority (
          tenant_id uuid NOT NULL REFERENCES platform.tenants(id), login_oid oid NOT NULL, login_name name NOT NULL,
          active boolean NOT NULL DEFAULT true, PRIMARY KEY(tenant_id,login_oid,login_name)
        );
        CREATE TABLE integration.direct_action_grants (
          tenant_id uuid NOT NULL,connection_id uuid NOT NULL,catalog_version integer NOT NULL,
          revision bigint NOT NULL CHECK(revision>0),active boolean NOT NULL,
          PRIMARY KEY(tenant_id,connection_id,catalog_version),
          FOREIGN KEY(tenant_id,connection_id,catalog_version) REFERENCES integration.direct_action_catalog(tenant_id,connection_id,schema_version)
        );
        CREATE TABLE integration.direct_action_grant_audit (
          id uuid PRIMARY KEY,tenant_id uuid NOT NULL,connection_id uuid NOT NULL,catalog_version integer NOT NULL,
          revision bigint NOT NULL,active boolean NOT NULL,actor name NOT NULL,correlation_id uuid NOT NULL,created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          FOREIGN KEY(tenant_id,connection_id,catalog_version) REFERENCES integration.direct_action_catalog(tenant_id,connection_id,schema_version)
        );
        ALTER TABLE integration.direct_action_worker_authority ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_worker_authority FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON integration.direct_action_worker_authority USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid) WITH CHECK(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        ALTER TABLE integration.direct_action_grants ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_grants FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON integration.direct_action_grants USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid) WITH CHECK(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        ALTER TABLE integration.direct_action_grant_audit ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_action_grant_audit FORCE ROW LEVEL SECURITY;
        CREATE POLICY tenant_scope ON integration.direct_action_grant_audit USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid) WITH CHECK(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.direct_action_worker_authority,integration.direct_action_grants,integration.direct_action_grant_audit FROM PUBLIC;
        ALTER TABLE integration.direct_action_outbox ADD COLUMN action_grant_revision bigint CHECK(action_grant_revision>0);
        CREATE FUNCTION integration.pin_direct_action_grant() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          SELECT g.revision INTO NEW.action_grant_revision FROM integration.direct_action_grants g
            WHERE (g.tenant_id,g.connection_id,g.catalog_version,g.active)=(NEW.tenant_id,NEW.connection_id,NEW.catalog_version,true) FOR SHARE;
          RETURN NEW;
        END $f$;
        CREATE TRIGGER pin_direct_action_grant BEFORE INSERT ON integration.direct_action_outbox FOR EACH ROW EXECUTE FUNCTION integration.pin_direct_action_grant();
        REVOKE ALL ON FUNCTION integration.pin_direct_action_grant() FROM PUBLIC;
        CREATE FUNCTION integration.guard_direct_action_grant_snapshot() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF NEW.action_grant_revision IS DISTINCT FROM OLD.action_grant_revision THEN RAISE EXCEPTION 'DIRECT_ACTION_GRANT_SNAPSHOT_IMMUTABLE' USING ERRCODE='23514'; END IF;
          RETURN NEW;
        END $f$;
        CREATE TRIGGER guard_direct_action_grant_snapshot BEFORE UPDATE OF action_grant_revision ON integration.direct_action_outbox FOR EACH ROW EXECUTE FUNCTION integration.guard_direct_action_grant_snapshot();
        REVOKE ALL ON FUNCTION integration.guard_direct_action_grant_snapshot() FROM PUBLIC;
        CREATE FUNCTION platform.set_direct_action_grant(t uuid,conn uuid,ver integer,enabled boolean,correlation uuid) RETURNS bigint
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE rev bigint;
        BEGIN
          IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          IF conn IS NULL OR ver IS NULL OR ver<1 OR enabled IS NULL OR correlation IS NULL THEN RAISE EXCEPTION 'DIRECT_ACTION_GRANT_ARGUMENT_INVALID' USING ERRCODE='22023'; END IF;
          PERFORM 1 FROM integration.direct_connections c WHERE (c.tenant_id,c.id)=(t,conn) FOR UPDATE;
          IF NOT FOUND THEN RAISE EXCEPTION 'DIRECT_ACTION_GRANT_UNAVAILABLE' USING ERRCODE='22023'; END IF;
          INSERT INTO integration.direct_action_grants(tenant_id,connection_id,catalog_version,revision,active) VALUES(t,conn,ver,1,enabled)
            ON CONFLICT(tenant_id,connection_id,catalog_version) DO UPDATE SET revision=integration.direct_action_grants.revision+1,active=excluded.active RETURNING revision INTO rev;
          INSERT INTO integration.direct_action_grant_audit(id,tenant_id,connection_id,catalog_version,revision,active,actor,correlation_id) VALUES(gen_random_uuid(),t,conn,ver,rev,enabled,session_user,correlation);
          RETURN rev;
        END $f$;
        REVOKE ALL ON FUNCTION platform.set_direct_action_grant(uuid,uuid,integer,boolean,uuid) FROM PUBLIC;
        CREATE FUNCTION integration.require_direct_action_worker(t uuid) RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          PERFORM 1 FROM integration.direct_action_worker_authority s JOIN pg_catalog.pg_roles r ON (r.oid,r.rolname)=(s.login_oid,s.login_name)
             WHERE s.tenant_id=t AND s.active AND r.rolname=session_user AND r.rolcanlogin AND NOT(r.rolsuper OR r.rolbypassrls OR r.rolcreaterole OR r.rolcreatedb OR r.rolreplication) FOR SHARE OF s;
          IF NOT FOUND THEN RAISE insufficient_privilege; END IF;
        END $f$;
        REVOKE ALL ON FUNCTION integration.require_direct_action_worker(uuid) FROM PUBLIC;
        DO $f$ BEGIN
          IF EXISTS(SELECT FROM pg_proc p CROSS JOIN LATERAL aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a
            WHERE p.oid IN ('platform.claim_direct_action(uuid,text,integer)'::regprocedure,'platform.read_direct_action_lease(uuid,uuid,uuid)'::regprocedure,'platform.permit_direct_action(uuid,uuid,uuid)'::regprocedure)
            AND a.grantee<>p.proowner) THEN RAISE EXCEPTION 'DIRECT_ACTION_AUTHORITY_PRIOR_GRANT_UNSAFE'; END IF;
        END $f$;
        ALTER FUNCTION platform.claim_direct_action(uuid,text,integer) RENAME TO unchecked_claim_direct_action;
        ALTER FUNCTION platform.read_direct_action_lease(uuid,uuid,uuid) RENAME TO unchecked_read_direct_action_lease;
        ALTER FUNCTION platform.permit_direct_action(uuid,uuid,uuid) RENAME TO unchecked_permit_direct_action;
        CREATE FUNCTION platform.claim_direct_action(t uuid,worker text,seconds integer)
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
        CREATE FUNCTION platform.read_direct_action_lease(t uuid,action uuid,lease uuid)
        RETURNS TABLE(connection_id uuid,catalog_version integer,origin text,method text,path text,ciphertext text,payload_hash bytea,credential_reference uuid,delivery_guarantee text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN PERFORM integration.require_direct_action_worker(t); RETURN QUERY SELECT * FROM platform.unchecked_read_direct_action_lease(t,action,lease); END $f$;
        CREATE FUNCTION platform.permit_direct_action(t uuid,action uuid,lease uuid)
        RETURNS TABLE(status text,permit_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE conn uuid; a integration.direct_action_outbox%ROWTYPE; g integration.direct_action_grants%ROWTYPE;
        BEGIN
          PERFORM integration.require_direct_action_worker(t);
          SELECT x.connection_id INTO conn FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action);
          IF NOT FOUND THEN RETURN QUERY SELECT 'unavailable'::text,NULL::uuid; RETURN; END IF;
          PERFORM 1 FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          SELECT * INTO a FROM integration.direct_action_outbox x WHERE (x.tenant_id,x.id)=(t,action) FOR UPDATE;
          SELECT * INTO g FROM integration.direct_action_grants x WHERE (x.tenant_id,x.connection_id,x.catalog_version)=(t,conn,a.catalog_version) FOR SHARE;
          IF NOT FOUND OR NOT g.active OR a.action_grant_revision IS NULL OR a.action_grant_revision<>g.revision THEN RETURN QUERY SELECT 'inactive'::text,NULL::uuid; RETURN; END IF;
          RETURN QUERY SELECT * FROM platform.unchecked_permit_direct_action(t,action,lease);
        END $f$;
        REVOKE ALL ON FUNCTION platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid) FROM PUBLIC;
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
          ) THEN RAISE EXCEPTION 'DIRECT_ACTION_AUTHORITY_ROLLBACK_UNSAFE'; END IF;
        END $f$;
        DROP FUNCTION platform.claim_direct_action(uuid,text,integer),platform.read_direct_action_lease(uuid,uuid,uuid),platform.permit_direct_action(uuid,uuid,uuid);
        ALTER FUNCTION platform.unchecked_claim_direct_action(uuid,text,integer) RENAME TO claim_direct_action;
        ALTER FUNCTION platform.unchecked_read_direct_action_lease(uuid,uuid,uuid) RENAME TO read_direct_action_lease;
        ALTER FUNCTION platform.unchecked_permit_direct_action(uuid,uuid,uuid) RENAME TO permit_direct_action;
        DROP TRIGGER pin_direct_action_grant ON integration.direct_action_outbox;
        DROP TRIGGER guard_direct_action_grant_snapshot ON integration.direct_action_outbox;
        DROP FUNCTION integration.pin_direct_action_grant(),integration.guard_direct_action_grant_snapshot(),integration.require_direct_action_worker(uuid),platform.set_direct_action_grant(uuid,uuid,integer,boolean,uuid);
        ALTER TABLE integration.direct_action_outbox DROP COLUMN action_grant_revision;
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        DROP TABLE integration.direct_action_grant_audit,integration.direct_action_grants,integration.direct_action_worker_authority;
        """);
}
