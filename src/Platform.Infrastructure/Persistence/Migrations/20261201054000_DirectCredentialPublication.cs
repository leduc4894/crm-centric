using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201054000_DirectCredentialPublication")]
public sealed class DirectCredentialPublication : Migration
{
    private const string PreviousActions = InitialChallengeDelivery.PriorActions +
        ",'installation.activated','installation.challenge_restarted','installation.disabled','installation.rotation_requested','installation.reapproval_requested','connection.created','connection.credential_reserved'";

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        ALTER TABLE integration.direct_credential_operations ADD COLUMN lease_fence uuid;
        ALTER TABLE integration.direct_credential_operations ADD COLUMN lease_until timestamptz;
        ALTER TABLE integration.direct_credential_operations ADD COLUMN reason_token text;
        ALTER TABLE integration.direct_credential_operations ADD COLUMN status_correlation uuid;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PreviousActions}},'connection.credential_published','connection.credential_failed','connection.credential_retry_required'));
        CREATE FUNCTION platform.claim_direct_credential(t uuid,conn uuid,op uuid,iss text,sub text,fence uuid,correlation uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE o integration.direct_credential_operations%ROWTYPE; v bigint;
        BEGIN
          BEGIN
            PERFORM integration.check_direct_connection_admin(t,iss,sub);
          EXCEPTION WHEN insufficient_privilege THEN
            PERFORM 1 FROM integration.direct_connections WHERE (tenant_id,id)=(t,conn) FOR UPDATE;
            UPDATE integration.direct_credential_operations SET state='failed',reason_token='DIRECT_CREDENTIAL_AUTH_REVOKED',status_correlation=correlation,lease_fence=NULL,lease_until=NULL
              WHERE (tenant_id,connection_id,id,actor_issuer,actor_subject)=(t,conn,op,iss,sub)
                AND state IN ('reserved','retry_required') AND (lease_until IS NULL OR lease_until<=clock_timestamp());
            IF FOUND THEN
              INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,iss,sub,'connection.credential_failed',conn,'Credential authorization revoked',correlation::text);
              RETURN 'auth_revoked';
            END IF;
            RETURN 'unavailable';
          END;
          SELECT version INTO v FROM integration.direct_connections WHERE (tenant_id,id)=(t,conn) AND state='draft' FOR UPDATE;
          IF NOT FOUND THEN RETURN 'unavailable'; END IF;
          SELECT * INTO o FROM integration.direct_credential_operations WHERE (tenant_id,connection_id,id,actor_issuer,actor_subject)=(t,conn,op,iss,sub) FOR UPDATE;
          IF NOT FOUND OR o.state NOT IN ('reserved','retry_required') THEN RETURN 'unavailable'; END IF;
          IF o.expected_version<>v THEN
            UPDATE integration.direct_credential_operations SET state='failed',reason_token='DIRECT_CREDENTIAL_STALE',status_correlation=correlation,lease_fence=NULL,lease_until=NULL
              WHERE (tenant_id,connection_id,id)=(t,conn,op);
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
              VALUES(gen_random_uuid(),t,iss,sub,'connection.credential_failed',conn,'Stale credential operation',correlation::text);
            RETURN 'stale';
          END IF;
          IF o.lease_until IS NOT NULL AND o.lease_until>clock_timestamp() THEN RETURN 'busy'; END IF;
          UPDATE integration.direct_credential_operations SET lease_fence=fence,lease_until=clock_timestamp()+interval '1 minute'
            WHERE (tenant_id,connection_id,id)=(t,conn,op);
          RETURN 'claimed';
        END $f$;
        CREATE FUNCTION platform.publish_direct_credential(t uuid,conn uuid,op uuid,iss text,sub text,fence uuid,correlation text)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE o integration.direct_credential_operations%ROWTYPE; v bigint; next_version bigint; public_id text;
        BEGIN
          BEGIN
            PERFORM integration.check_direct_connection_admin(t,iss,sub);
          EXCEPTION WHEN insufficient_privilege THEN
            PERFORM 1 FROM integration.direct_connections WHERE (tenant_id,id)=(t,conn) FOR UPDATE;
            UPDATE integration.direct_credential_operations SET state='failed',reason_token='DIRECT_CREDENTIAL_AUTH_REVOKED',status_correlation=correlation::uuid,lease_fence=NULL,lease_until=NULL
              WHERE (tenant_id,connection_id,id,actor_issuer,actor_subject)=(t,conn,op,iss,sub)
                AND state IN ('reserved','retry_required') AND lease_fence=fence AND lease_until>clock_timestamp();
            IF FOUND THEN
              INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,iss,sub,'connection.credential_failed',conn,'Credential authorization revoked',correlation::text);
              RETURN 'auth_revoked';
            END IF;
            RETURN 'unavailable';
          END;
          SELECT version INTO v FROM integration.direct_connections WHERE (tenant_id,id)=(t,conn) AND state='draft' FOR UPDATE;
          IF NOT FOUND THEN RETURN 'unavailable'; END IF;
          SELECT * INTO o FROM integration.direct_credential_operations WHERE (tenant_id,connection_id,id,actor_issuer,actor_subject)=(t,conn,op,iss,sub) FOR UPDATE;
          IF NOT FOUND OR o.state NOT IN ('reserved','retry_required') OR o.lease_fence IS DISTINCT FROM fence OR o.lease_until<=clock_timestamp() THEN RETURN 'unavailable'; END IF;
          IF o.expected_version<>v THEN
            UPDATE integration.direct_credential_operations SET state='failed',reason_token='DIRECT_CREDENTIAL_STALE',status_correlation=correlation::uuid,lease_fence=NULL,lease_until=NULL
              WHERE (tenant_id,connection_id,id)=(t,conn,op);
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
              VALUES(gen_random_uuid(),t,iss,sub,'connection.credential_failed',conn,'Stale credential operation',correlation);
            RETURN 'stale';
          END IF;
          SELECT coalesce(max(version),0)+1 INTO next_version FROM integration.direct_credential_bindings WHERE (tenant_id,connection_id,slot)=(t,conn,o.slot);
          UPDATE integration.direct_credential_bindings SET status='revoked' WHERE (tenant_id,connection_id,slot,status)=(t,conn,o.slot,'active');
          IF o.slot='inbound-hmac' THEN public_id=gen_random_uuid()::text; END IF;
          INSERT INTO integration.direct_credential_bindings(tenant_id,connection_id,slot,version,reference_id,public_key_id,status)
            VALUES(t,conn,o.slot,next_version,op,public_id,'active');
          UPDATE integration.direct_connections SET version=version+1 WHERE (tenant_id,id)=(t,conn);
          UPDATE integration.direct_credential_operations SET state='published',lease_fence=NULL,lease_until=NULL WHERE (tenant_id,connection_id,id)=(t,conn,op);
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,iss,sub,'connection.credential_published',conn,'Credential material published',correlation);
          RETURN 'published';
        END $f$;
        CREATE FUNCTION platform.retry_direct_credential(t uuid,conn uuid,op uuid,iss text,sub text,fence uuid,correlation uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE o integration.direct_credential_operations%ROWTYPE; v bigint; next_state text;
        BEGIN
          BEGIN
            PERFORM integration.check_direct_connection_admin(t,iss,sub);
          EXCEPTION WHEN insufficient_privilege THEN
            PERFORM 1 FROM integration.direct_connections WHERE (tenant_id,id)=(t,conn) FOR UPDATE;
            UPDATE integration.direct_credential_operations SET state='failed',reason_token='DIRECT_CREDENTIAL_AUTH_REVOKED',status_correlation=correlation::uuid,lease_fence=NULL,lease_until=NULL
              WHERE (tenant_id,connection_id,id,actor_issuer,actor_subject)=(t,conn,op,iss,sub)
                AND state IN ('reserved','retry_required') AND lease_fence=fence AND lease_until>clock_timestamp();
            IF FOUND THEN
              INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,iss,sub,'connection.credential_failed',conn,'Credential authorization revoked',correlation::text);
              RETURN 'auth_revoked';
            END IF;
            RETURN 'unavailable';
          END;
          SELECT version INTO v FROM integration.direct_connections WHERE (tenant_id,id)=(t,conn) AND state='draft' FOR UPDATE;
          IF NOT FOUND THEN RETURN 'unavailable'; END IF;
          SELECT * INTO o FROM integration.direct_credential_operations WHERE (tenant_id,connection_id,id,actor_issuer,actor_subject)=(t,conn,op,iss,sub) FOR UPDATE;
          IF NOT FOUND OR o.state NOT IN ('reserved','retry_required') OR o.lease_fence IS DISTINCT FROM fence OR o.lease_until<=clock_timestamp() THEN RETURN 'unavailable'; END IF;
          IF o.expected_version<>v THEN next_state='failed'; ELSE next_state='retry_required'; END IF;
          UPDATE integration.direct_credential_operations SET state=next_state,reason_token=CASE WHEN next_state='failed' THEN 'DIRECT_CREDENTIAL_STALE' ELSE 'DIRECT_CREDENTIAL_STORE_UNAVAILABLE' END,
            status_correlation=correlation,lease_fence=NULL,lease_until=NULL WHERE (tenant_id,connection_id,id)=(t,conn,op);
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,iss,sub,CASE WHEN next_state='failed' THEN 'connection.credential_failed' ELSE 'connection.credential_retry_required' END,conn,'Credential operation needs attention',correlation::text);
          RETURN next_state;
        END $f$;
        CREATE FUNCTION platform.direct_recovery_candidates(t uuid,after_connection uuid,after_operation uuid,page_size integer)
        RETURNS TABLE(connection_id uuid,operation_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          IF page_size<1 OR page_size>100 OR (after_connection IS NULL)<>(after_operation IS NULL) THEN RAISE invalid_parameter_value; END IF;
          RETURN QUERY SELECT o.connection_id,o.id FROM integration.direct_credential_operations o
            WHERE o.tenant_id=t AND (after_connection IS NULL OR (o.connection_id,o.id)>(after_connection,after_operation))
              AND o.state IN ('reserved','retry_required') AND o.created_at>clock_timestamp()-interval '24 hours'
              AND (o.lease_until IS NULL OR o.lease_until<=clock_timestamp())
            ORDER BY o.connection_id,o.id LIMIT page_size;
        END $f$;
        REVOKE ALL ON FUNCTION platform.direct_recovery_candidates(uuid,uuid,uuid,integer) FROM PUBLIC;
        CREATE FUNCTION platform.direct_recovery_metadata(t uuid,conn uuid,op uuid)
        RETURNS TABLE(actor_issuer text,actor_subject text,slot text,idempotency_key uuid,fingerprint bytea)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          RETURN QUERY SELECT o.actor_issuer,o.actor_subject,o.slot,o.idempotency_key,o.fingerprint
            FROM integration.direct_credential_operations o WHERE (o.tenant_id,o.connection_id,o.id)=(t,conn,op)
              AND o.state IN ('reserved','retry_required');
        END $f$;
        REVOKE ALL ON FUNCTION platform.direct_recovery_metadata(uuid,uuid,uuid) FROM PUBLIC;
        CREATE FUNCTION platform.direct_cleanup_candidates(t uuid,after_connection uuid,after_operation uuid,page_size integer)
        RETURNS TABLE(connection_id uuid,operation_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          IF page_size<1 OR page_size>100 OR (after_connection IS NULL)<>(after_operation IS NULL) THEN RAISE invalid_parameter_value; END IF;
          RETURN QUERY SELECT o.connection_id,o.id FROM integration.direct_credential_operations o
            WHERE o.tenant_id=t AND (after_connection IS NULL OR (o.connection_id,o.id)>(after_connection,after_operation))
              AND (o.state='failed' OR (o.state IN ('reserved','retry_required') AND o.created_at<=clock_timestamp()-interval '24 hours'))
              AND NOT EXISTS (SELECT FROM integration.direct_credential_bindings b
                WHERE (b.tenant_id,b.connection_id,b.reference_id)=(t,o.connection_id,o.id))
            ORDER BY o.connection_id,o.id LIMIT page_size;
        END $f$;
        REVOKE ALL ON FUNCTION platform.direct_cleanup_candidates(uuid,uuid,uuid,integer) FROM PUBLIC;
        CREATE FUNCTION platform.expire_direct_credential(t uuid,conn uuid,op uuid,correlation uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE o integration.direct_credential_operations%ROWTYPE;
        BEGIN
          IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          PERFORM 1 FROM integration.direct_connections WHERE (tenant_id,id)=(t,conn) FOR UPDATE;
          SELECT * INTO o FROM integration.direct_credential_operations WHERE (tenant_id,connection_id,id)=(t,conn,op) FOR UPDATE;
          IF NOT FOUND OR o.state NOT IN ('reserved','retry_required') OR o.created_at>clock_timestamp()-interval '24 hours'
              OR (o.lease_until IS NOT NULL AND o.lease_until>clock_timestamp()) THEN RETURN 'protected'; END IF;
          UPDATE integration.direct_credential_operations SET state='failed',reason_token='DIRECT_CREDENTIAL_EXPIRED',status_correlation=correlation,lease_fence=NULL,lease_until=NULL
            WHERE (tenant_id,connection_id,id)=(t,conn,op);
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,o.actor_issuer,o.actor_subject,'connection.credential_failed',conn,'Credential reservation expired',correlation::text);
          RETURN 'expired';
        END $f$;
        REVOKE ALL ON FUNCTION platform.expire_direct_credential(uuid,uuid,uuid,uuid) FROM PUBLIC;
        CREATE FUNCTION platform.direct_credential_cleanup_slot(t uuid,conn uuid,op uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE result text;
        BEGIN
          IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          SELECT o.slot INTO result FROM integration.direct_credential_operations o
            WHERE (o.tenant_id,o.connection_id,o.id)=(t,conn,op) AND o.state='failed'
              AND NOT EXISTS (SELECT FROM integration.direct_credential_bindings b
                WHERE (b.tenant_id,b.connection_id,b.reference_id)=(t,conn,op));
          RETURN result;
        END $f$;
        REVOKE ALL ON FUNCTION platform.direct_credential_cleanup_slot(uuid,uuid,uuid) FROM PUBLIC;
        REVOKE ALL ON FUNCTION platform.claim_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid),platform.publish_direct_credential(uuid,uuid,uuid,text,text,uuid,text),platform.retry_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid) FROM PUBLIC;
        DO $acl$ BEGIN
          IF EXISTS (SELECT FROM pg_catalog.pg_proc p CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
              WHERE p.oid IN ('platform.claim_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid)'::regprocedure,
                              'platform.publish_direct_credential(uuid,uuid,uuid,text,text,uuid,text)'::regprocedure,
                              'platform.retry_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid)'::regprocedure,
                              'platform.direct_credential_cleanup_slot(uuid,uuid,uuid)'::regprocedure,
                              'platform.expire_direct_credential(uuid,uuid,uuid,uuid)'::regprocedure,
                              'platform.direct_cleanup_candidates(uuid,uuid,uuid,integer)'::regprocedure,
                              'platform.direct_recovery_metadata(uuid,uuid,uuid)'::regprocedure,
                              'platform.direct_recovery_candidates(uuid,uuid,uuid,integer)'::regprocedure)
                AND a.grantee<>p.proowner) THEN
            RAISE EXCEPTION 'DIRECT_CREDENTIAL_ACL_INVALID' USING ERRCODE='42501';
          END IF;
        END $acl$;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        LOCK TABLE integration.direct_credential_operations, integration.direct_credential_bindings IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_credential_operations NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_credential_bindings NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_credential_operations WHERE state='published') OR
             EXISTS (SELECT FROM integration.direct_credential_bindings) OR
             EXISTS (SELECT FROM audit.entries WHERE action IN ('connection.credential_published','connection.credential_failed','connection.credential_retry_required')) THEN
            RAISE EXCEPTION 'DIRECT_CREDENTIAL_ROLLBACK_UNSAFE' USING ERRCODE='23514';
          END IF;
        END $f$;
        ALTER TABLE integration.direct_credential_operations FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_credential_bindings FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.direct_recovery_candidates(uuid,uuid,uuid,integer);
        DROP FUNCTION platform.direct_recovery_metadata(uuid,uuid,uuid);
        DROP FUNCTION platform.direct_cleanup_candidates(uuid,uuid,uuid,integer);
        DROP FUNCTION platform.expire_direct_credential(uuid,uuid,uuid,uuid);
        DROP FUNCTION platform.direct_credential_cleanup_slot(uuid,uuid,uuid);
        DROP FUNCTION platform.claim_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid),platform.publish_direct_credential(uuid,uuid,uuid,text,text,uuid,text),platform.retry_direct_credential(uuid,uuid,uuid,text,text,uuid,uuid);
        ALTER TABLE integration.direct_credential_operations DROP COLUMN lease_fence, DROP COLUMN lease_until, DROP COLUMN reason_token, DROP COLUMN status_correlation;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PreviousActions}}));
        """);
}
