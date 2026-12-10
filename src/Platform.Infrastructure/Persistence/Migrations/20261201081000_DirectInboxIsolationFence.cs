using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201081000_DirectInboxIsolationFence")]
public sealed class DirectInboxIsolationFence : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE OR REPLACE FUNCTION platform.ingress_direct_inbox_probe(t uuid,conn uuid,reference uuid,credential_version bigint,digest bytea,body_digest bytea,schema_ver integer)
        RETURNS TABLE(status text,inbox_id uuid,catalog_source text,catalog_type text,email_pointer text,data_schema jsonb)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE ingress_role oid:=to_regrole('crm_direct_inbox_ingress'); prior text:=current_setting('crm.tenant_id',true);
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN
            RAISE EXCEPTION 'DIRECT_INGRESS_ISOLATION_UNSUPPORTED' USING ERRCODE='25001';
          END IF;
          IF ingress_role IS NULL OR NOT pg_has_role(session_user,ingress_role,'MEMBER') THEN RAISE insufficient_privilege; END IF;
          IF t IS NULL THEN RAISE insufficient_privilege; END IF;
          PERFORM set_config('crm.tenant_id',t::text,true);
          RETURN QUERY SELECT p.status,p.inbox_id,p.catalog_source,p.catalog_type,p.email_pointer,p.data_schema
            FROM integration.probe_direct_inbox(t,conn,reference,credential_version,digest,body_digest,schema_ver) p;
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true);
        EXCEPTION WHEN OTHERS THEN
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true); RAISE;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.ingress_direct_inbox_admit(t uuid,conn uuid,reference uuid,credential_version bigint,
          proposed_id uuid,digest bytea,body_digest bytea,schema_ver integer,protected_body text)
        RETURNS TABLE(inbox_id uuid,status text) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE ingress_role oid:=to_regrole('crm_direct_inbox_ingress'); prior text:=current_setting('crm.tenant_id',true);
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN
            RAISE EXCEPTION 'DIRECT_INGRESS_ISOLATION_UNSUPPORTED' USING ERRCODE='25001';
          END IF;
          IF ingress_role IS NULL OR NOT pg_has_role(session_user,ingress_role,'MEMBER') THEN RAISE insufficient_privilege; END IF;
          IF t IS NULL THEN RAISE insufficient_privilege; END IF;
          PERFORM set_config('crm.tenant_id',t::text,true);
          RETURN QUERY SELECT a.inbox_id,a.status FROM integration.admit_direct_inbox(t,conn,reference,credential_version,
            proposed_id,digest,body_digest,schema_ver,protected_body) a;
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true);
        EXCEPTION WHEN OTHERS THEN
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true); RAISE;
        END $f$;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_event_inbox IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_event_inbox NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS (SELECT 1 FROM integration.direct_event_inbox) THEN
            RAISE EXCEPTION 'DIRECT_INGRESS_ISOLATION_ROLLBACK_UNSAFE';
          END IF;
        END $f$;
        ALTER TABLE integration.direct_event_inbox FORCE ROW LEVEL SECURITY;
        CREATE OR REPLACE FUNCTION platform.ingress_direct_inbox_probe(t uuid,conn uuid,reference uuid,credential_version bigint,digest bytea,body_digest bytea,schema_ver integer)
        RETURNS TABLE(status text,inbox_id uuid,catalog_source text,catalog_type text,email_pointer text,data_schema jsonb)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE ingress_role oid:=to_regrole('crm_direct_inbox_ingress'); prior text:=current_setting('crm.tenant_id',true);
        BEGIN
          IF ingress_role IS NULL OR NOT pg_has_role(session_user,ingress_role,'MEMBER') THEN RAISE insufficient_privilege; END IF;
          IF t IS NULL THEN RAISE insufficient_privilege; END IF;
          PERFORM set_config('crm.tenant_id',t::text,true);
          RETURN QUERY SELECT p.status,p.inbox_id,p.catalog_source,p.catalog_type,p.email_pointer,p.data_schema
            FROM integration.probe_direct_inbox(t,conn,reference,credential_version,digest,body_digest,schema_ver) p;
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true);
        EXCEPTION WHEN OTHERS THEN
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true); RAISE;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.ingress_direct_inbox_admit(t uuid,conn uuid,reference uuid,credential_version bigint,
          proposed_id uuid,digest bytea,body_digest bytea,schema_ver integer,protected_body text)
        RETURNS TABLE(inbox_id uuid,status text) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE ingress_role oid:=to_regrole('crm_direct_inbox_ingress'); prior text:=current_setting('crm.tenant_id',true);
        BEGIN
          IF ingress_role IS NULL OR NOT pg_has_role(session_user,ingress_role,'MEMBER') THEN RAISE insufficient_privilege; END IF;
          IF t IS NULL THEN RAISE insufficient_privilege; END IF;
          PERFORM set_config('crm.tenant_id',t::text,true);
          RETURN QUERY SELECT a.inbox_id,a.status FROM integration.admit_direct_inbox(t,conn,reference,credential_version,
            proposed_id,digest,body_digest,schema_ver,protected_body) a;
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true);
        EXCEPTION WHEN OTHERS THEN
          PERFORM set_config('crm.tenant_id',coalesce(prior,''),true); RAISE;
        END $f$;
        """);
}
