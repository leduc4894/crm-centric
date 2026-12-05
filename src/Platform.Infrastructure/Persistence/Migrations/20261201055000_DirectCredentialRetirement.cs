using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201055000_DirectCredentialRetirement")]
public sealed class DirectCredentialRetirement : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        LOCK TABLE integration.direct_credential_operations, integration.direct_credential_bindings IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_credential_operations NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_credential_bindings NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_credential_bindings ALTER COLUMN reference_id DROP NOT NULL;
        ALTER TABLE integration.direct_credential_bindings ADD COLUMN retired_reference_id uuid;
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_credential_bindings b
              WHERE b.status='revoked' AND NOT EXISTS (SELECT FROM integration.direct_credential_operations o
                WHERE (o.tenant_id,o.connection_id,o.id)=(b.tenant_id,b.connection_id,b.reference_id) AND o.state='published')) THEN
            RAISE EXCEPTION 'DIRECT_CREDENTIAL_RETIREMENT_INCONSISTENT' USING ERRCODE='23514';
          END IF;
        END $f$;
        UPDATE integration.direct_credential_operations o SET state='revoked'
          FROM integration.direct_credential_bindings b WHERE b.status='revoked'
            AND (o.tenant_id,o.connection_id,o.id)=(b.tenant_id,b.connection_id,b.reference_id);
        UPDATE integration.direct_credential_bindings SET retired_reference_id=reference_id,reference_id=NULL WHERE status='revoked';
        ALTER TABLE integration.direct_credential_bindings ADD CONSTRAINT direct_binding_reference_status CHECK (
          (status='active' AND reference_id IS NOT NULL AND retired_reference_id IS NULL) OR
          (status='revoked' AND reference_id IS NULL AND retired_reference_id IS NOT NULL));
        ALTER TABLE integration.direct_credential_operations FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_credential_bindings FORCE ROW LEVEL SECURITY;
        CREATE FUNCTION integration.retire_direct_binding() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF OLD.status='active' AND NEW.status='revoked' THEN
            UPDATE integration.direct_credential_operations SET state='revoked'
              WHERE (tenant_id,connection_id,id)=(OLD.tenant_id,OLD.connection_id,OLD.reference_id) AND state='published';
            IF NOT FOUND THEN RAISE EXCEPTION 'DIRECT_CREDENTIAL_RETIREMENT_INCONSISTENT' USING ERRCODE='23514'; END IF;
            NEW.retired_reference_id=OLD.reference_id;
            NEW.reference_id=NULL;
          END IF;
          RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION integration.retire_direct_binding() FROM PUBLIC;
        DO $acl$ BEGIN
          IF EXISTS (SELECT FROM pg_catalog.pg_proc p CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
              WHERE p.oid='integration.retire_direct_binding()'::regprocedure AND a.grantee<>p.proowner) THEN
            RAISE EXCEPTION 'DIRECT_CREDENTIAL_ACL_INVALID' USING ERRCODE='42501';
          END IF;
        END $acl$;
        CREATE TRIGGER direct_binding_retirement BEFORE UPDATE OF status ON integration.direct_credential_bindings
          FOR EACH ROW EXECUTE FUNCTION integration.retire_direct_binding();
        {{CleanupRoutines("o.state IN ('failed','revoked')")}}
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        LOCK TABLE integration.direct_credential_operations, integration.direct_credential_bindings IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_credential_bindings NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_credential_bindings WHERE status='revoked') THEN
            RAISE EXCEPTION 'DIRECT_CREDENTIAL_RETIREMENT_ROLLBACK_UNSAFE' USING ERRCODE='23514';
          END IF;
        END $f$;
        ALTER TABLE integration.direct_credential_bindings FORCE ROW LEVEL SECURITY;
        DROP TRIGGER direct_binding_retirement ON integration.direct_credential_bindings;
        DROP FUNCTION integration.retire_direct_binding();
        ALTER TABLE integration.direct_credential_bindings DROP CONSTRAINT direct_binding_reference_status;
        ALTER TABLE integration.direct_credential_bindings DROP COLUMN retired_reference_id;
        ALTER TABLE integration.direct_credential_bindings ALTER COLUMN reference_id SET NOT NULL;
        {{CleanupRoutines("o.state='failed'")}}
        """);

    private static string CleanupRoutines(string terminalPredicate) => $$"""
        CREATE OR REPLACE FUNCTION platform.direct_credential_cleanup_slot(t uuid,conn uuid,op uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE result text;
        BEGIN
          IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          SELECT o.slot INTO result FROM integration.direct_credential_operations o
            WHERE (o.tenant_id,o.connection_id,o.id)=(t,conn,op) AND {{terminalPredicate}}
              AND NOT EXISTS (SELECT FROM integration.direct_credential_bindings b
                WHERE (b.tenant_id,b.connection_id,b.reference_id)=(t,conn,op));
          RETURN result;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.direct_cleanup_candidates(t uuid,after_connection uuid,after_operation uuid,page_size integer)
        RETURNS TABLE(connection_id uuid,operation_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          IF page_size<1 OR page_size>100 OR (after_connection IS NULL)<>(after_operation IS NULL) THEN RAISE invalid_parameter_value; END IF;
          RETURN QUERY SELECT o.connection_id,o.id FROM integration.direct_credential_operations o
            WHERE o.tenant_id=t AND (after_connection IS NULL OR (o.connection_id,o.id)>(after_connection,after_operation))
              AND ({{terminalPredicate}} OR (o.state IN ('reserved','retry_required') AND o.created_at<=clock_timestamp()-interval '24 hours'))
              AND NOT EXISTS (SELECT FROM integration.direct_credential_bindings b
                WHERE (b.tenant_id,b.connection_id,b.reference_id)=(t,o.connection_id,o.id))
            ORDER BY o.connection_id,o.id LIMIT page_size;
        END $f$;
        """;
}
