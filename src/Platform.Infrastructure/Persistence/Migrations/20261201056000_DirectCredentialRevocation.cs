using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201056000_DirectCredentialRevocation")]
public sealed class DirectCredentialRevocation : Migration
{
    private const string PriorActions = InitialChallengeDelivery.PriorActions +
        ",'installation.activated','installation.challenge_restarted','installation.disabled','installation.rotation_requested','installation.reapproval_requested','connection.created','connection.credential_reserved','connection.credential_published','connection.credential_failed','connection.credential_retry_required'";

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        ALTER TABLE integration.direct_credential_operations ADD COLUMN operation_kind text NOT NULL DEFAULT 'write' CHECK(operation_kind IN ('write','revoke'));
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}},'connection.credential_revoked'));
        CREATE FUNCTION platform.revoke_direct_credential(t uuid,conn uuid,slot_name text,request_key uuid,expected_version bigint,iss text,sub text,correlation text)
        RETURNS TABLE(status text,operation_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE current_version bigint; prior integration.direct_credential_operations%ROWTYPE; new_id uuid;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          IF slot_name IS NULL OR slot_name NOT IN ('inbound-hmac','outbound-api-key') OR request_key IS NULL
             OR request_key='00000000-0000-0000-0000-000000000000'::uuid OR expected_version IS NULL OR expected_version<1
             OR correlation IS NULL OR length(correlation)=0 THEN RAISE EXCEPTION 'DIRECT_CREDENTIAL_INVALID' USING ERRCODE='22023'; END IF;
          SELECT d.version INTO current_version FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) AND d.state='draft' FOR UPDATE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::uuid; RETURN; END IF;
          SELECT * INTO prior FROM integration.direct_credential_operations o
            WHERE (o.tenant_id,o.connection_id,o.actor_issuer,o.actor_subject,o.slot,o.idempotency_key)=(t,conn,iss,sub,slot_name,request_key);
          IF FOUND THEN
            IF prior.operation_kind<>'revoke' OR prior.expected_version<>expected_version THEN RETURN QUERY SELECT 'conflict'::text,NULL::uuid;
            ELSE RETURN QUERY SELECT prior.state,prior.id; END IF;
            RETURN;
          END IF;
          IF current_version<>expected_version THEN RETURN QUERY SELECT 'stale'::text,NULL::uuid; RETURN; END IF;
          IF NOT EXISTS (SELECT FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.slot,b.status)=(t,conn,slot_name,'active'))
             AND NOT EXISTS (SELECT FROM integration.direct_credential_operations o WHERE (o.tenant_id,o.connection_id,o.slot)=(t,conn,slot_name)
               AND o.operation_kind='write' AND o.state IN ('reserved','retry_required')) THEN
            RETURN QUERY SELECT 'not_found'::text,NULL::uuid; RETURN;
          END IF;
          UPDATE integration.direct_credential_bindings b SET status='revoked' WHERE (b.tenant_id,b.connection_id,b.slot,b.status)=(t,conn,slot_name,'active');
          UPDATE integration.direct_credential_operations SET state='revoked',reason_token='DIRECT_CREDENTIAL_REVOKED',status_correlation=correlation::uuid,
            lease_fence=NULL,lease_until=NULL WHERE (tenant_id,connection_id,slot)=(t,conn,slot_name) AND operation_kind='write' AND state IN ('reserved','retry_required');
          INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,actor_issuer,actor_subject,slot,idempotency_key,fingerprint,expected_version,state,operation_kind,reason_token,status_correlation)
            VALUES(t,conn,iss,sub,slot_name,request_key,decode(repeat('00',32),'hex'),expected_version,'revoked','revoke','DIRECT_CREDENTIAL_REVOKED',correlation::uuid) RETURNING id INTO new_id;
          UPDATE integration.direct_connections SET version=version+1 WHERE (tenant_id,id)=(t,conn);
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,iss,sub,'connection.credential_revoked',conn,'Credential revoked',correlation);
          RETURN QUERY SELECT 'revoked'::text,new_id;
        END $f$;
        CREATE FUNCTION platform.direct_recovery_terminal(t uuid,conn uuid,op uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE result text;
        BEGIN
          IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          SELECT o.state INTO result FROM integration.direct_credential_operations o
            WHERE (o.tenant_id,o.connection_id,o.id)=(t,conn,op) AND o.operation_kind='write' AND o.state IN ('published','revoked','failed');
          RETURN result;
        END $f$;
        REVOKE ALL ON FUNCTION platform.direct_recovery_terminal(uuid,uuid,uuid) FROM PUBLIC;
        REVOKE ALL ON FUNCTION platform.revoke_direct_credential(uuid,uuid,text,uuid,bigint,text,text,text) FROM PUBLIC;
        DO $acl$ BEGIN
          IF EXISTS (SELECT FROM pg_catalog.pg_proc p CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
             WHERE p.oid IN ('platform.revoke_direct_credential(uuid,uuid,text,uuid,bigint,text,text,text)'::regprocedure,'platform.direct_recovery_terminal(uuid,uuid,uuid)'::regprocedure) AND a.grantee<>p.proowner) THEN
            RAISE EXCEPTION 'DIRECT_CREDENTIAL_ACL_INVALID' USING ERRCODE='42501';
          END IF;
        END $acl$;
        {{CleanupRoutines("AND o.operation_kind='write'")}}
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        LOCK TABLE integration.direct_credential_operations IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_credential_operations NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_credential_operations WHERE operation_kind='revoke') THEN
            RAISE EXCEPTION 'DIRECT_CREDENTIAL_REVOCATION_ROLLBACK_UNSAFE' USING ERRCODE='23514';
          END IF;
        END $f$;
        ALTER TABLE integration.direct_credential_operations FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.direct_recovery_terminal(uuid,uuid,uuid);
        DROP FUNCTION platform.revoke_direct_credential(uuid,uuid,text,uuid,bigint,text,text,text);
        {{CleanupRoutines("")}}
        ALTER TABLE integration.direct_credential_operations DROP COLUMN operation_kind;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}}));
        """);

    private static string CleanupRoutines(string filter) => $$"""
        CREATE OR REPLACE FUNCTION platform.direct_credential_cleanup_slot(t uuid,conn uuid,op uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE result text;
        BEGIN
          IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          SELECT o.slot INTO result FROM integration.direct_credential_operations o
            WHERE (o.tenant_id,o.connection_id,o.id)=(t,conn,op) AND o.state IN ('failed','revoked') {{filter}}
              AND NOT EXISTS (SELECT FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.reference_id)=(t,conn,op));
          RETURN result;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.direct_cleanup_candidates(t uuid,after_connection uuid,after_operation uuid,page_size integer)
        RETURNS TABLE(connection_id uuid,operation_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          IF page_size<1 OR page_size>100 OR (after_connection IS NULL)<>(after_operation IS NULL) THEN RAISE invalid_parameter_value; END IF;
          RETURN QUERY SELECT o.connection_id,o.id FROM integration.direct_credential_operations o
            WHERE o.tenant_id=t AND (after_connection IS NULL OR (o.connection_id,o.id)>(after_connection,after_operation)) {{filter}}
              AND (o.state IN ('failed','revoked') OR (o.state IN ('reserved','retry_required') AND o.created_at<=clock_timestamp()-interval '24 hours'))
              AND NOT EXISTS (SELECT FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.reference_id)=(t,o.connection_id,o.id))
            ORDER BY o.connection_id,o.id LIMIT page_size;
        END $f$;
        """;
}
