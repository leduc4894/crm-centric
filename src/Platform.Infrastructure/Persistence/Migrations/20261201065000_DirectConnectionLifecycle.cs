using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201065000_DirectConnectionLifecycle")]
public sealed class DirectConnectionLifecycle : Migration
{
    private const string PriorActions = InitialChallengeDelivery.PriorActions +
        ",'installation.activated','installation.challenge_restarted','installation.disabled','installation.rotation_requested','installation.reapproval_requested','connection.created','connection.credential_reserved','connection.credential_published','connection.credential_failed','connection.credential_retry_required','connection.credential_revoked','connection.event_catalog_created'";

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        ALTER TABLE integration.direct_connections DROP CONSTRAINT direct_connections_state_check;
        ALTER TABLE integration.direct_connections ADD CONSTRAINT direct_connections_state_check CHECK(state IN ('draft','active','disabled'));
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}},'connection.activated','connection.disabled'));
        CREATE OR REPLACE FUNCTION platform.claim_direct_credential(t uuid,conn uuid,op uuid,iss text,sub text,fence uuid,correlation uuid)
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
          SELECT version INTO v FROM integration.direct_connections WHERE (tenant_id,id)=(t,conn) AND state IN ('draft','active','disabled') FOR UPDATE;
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
        CREATE OR REPLACE FUNCTION platform.publish_direct_credential(t uuid,conn uuid,op uuid,iss text,sub text,fence uuid,correlation text)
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
          SELECT version INTO v FROM integration.direct_connections WHERE (tenant_id,id)=(t,conn) AND state IN ('draft','active','disabled') FOR UPDATE;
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
        CREATE OR REPLACE FUNCTION platform.retry_direct_credential(t uuid,conn uuid,op uuid,iss text,sub text,fence uuid,correlation uuid)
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
          SELECT version INTO v FROM integration.direct_connections WHERE (tenant_id,id)=(t,conn) AND state IN ('draft','active','disabled') FOR UPDATE;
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
        CREATE OR REPLACE FUNCTION platform.revoke_direct_credential(t uuid,conn uuid,slot_name text,request_key uuid,expected_version bigint,iss text,sub text,correlation text)
        RETURNS TABLE(status text,operation_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE current_version bigint; prior integration.direct_credential_operations%ROWTYPE; new_id uuid;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          IF slot_name IS NULL OR slot_name NOT IN ('inbound-hmac','outbound-api-key') OR request_key IS NULL
             OR request_key='00000000-0000-0000-0000-000000000000'::uuid OR expected_version IS NULL OR expected_version<1
             OR correlation IS NULL OR length(correlation)=0 THEN RAISE EXCEPTION 'DIRECT_CREDENTIAL_INVALID' USING ERRCODE='22023'; END IF;
          SELECT d.version INTO current_version FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) AND d.state IN ('draft','active','disabled') FOR UPDATE;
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
        CREATE OR REPLACE FUNCTION platform.read_direct_credential_test(t uuid,conn uuid,slot_name text,expected bigint,iss text,sub text)
        RETURNS TABLE(operation_id uuid,request_id uuid,actor_issuer text,actor_subject text,fingerprint bytea)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          RETURN QUERY SELECT o.id,o.idempotency_key,o.actor_issuer,o.actor_subject,o.fingerprint
          FROM integration.direct_connections d
          JOIN integration.direct_credential_bindings b ON (b.tenant_id,b.connection_id)=(d.tenant_id,d.id)
          JOIN integration.direct_credential_operations o ON (o.tenant_id,o.connection_id,o.id)=(b.tenant_id,b.connection_id,b.reference_id)
          WHERE (d.tenant_id,d.id,d.version)=(t,conn,expected) AND d.state IN ('draft','active')
            AND (b.slot,b.status,o.state)=(slot_name,'active','published');
        END $f$;
        CREATE OR REPLACE FUNCTION platform.admit_direct_credential_test(t uuid,conn uuid,iss text,sub text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE now_at timestamptz := clock_timestamp(); total integer; per_connection integer;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          IF conn='00000000-0000-0000-0000-000000000000'::uuid OR NOT EXISTS
            (SELECT FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) AND d.state IN ('draft','active')) THEN
            RETURN false;
          END IF;
          INSERT INTO integration.direct_credential_test_limits AS l(tenant_id,connection_id,started_at,requests)
            VALUES(t,'00000000-0000-0000-0000-000000000000'::uuid,now_at,1)
            ON CONFLICT (tenant_id,connection_id) DO UPDATE SET
              started_at=CASE WHEN l.started_at <= now_at-interval '1 minute' THEN now_at ELSE l.started_at END,
              requests=CASE WHEN l.started_at <= now_at-interval '1 minute' THEN 1 ELSE least(l.requests+1,31) END
            RETURNING requests INTO total;
          INSERT INTO integration.direct_credential_test_limits AS l(tenant_id,connection_id,started_at,requests)
            VALUES(t,conn,now_at,1)
            ON CONFLICT (tenant_id,connection_id) DO UPDATE SET
              started_at=CASE WHEN l.started_at <= now_at-interval '1 minute' THEN now_at ELSE l.started_at END,
              requests=CASE WHEN l.started_at <= now_at-interval '1 minute' THEN 1 ELSE least(l.requests+1,31) END
            RETURNING requests INTO per_connection;
          RETURN total <= 30 AND per_connection <= 5;
        END $f$;
        CREATE FUNCTION platform.transition_direct_connection(t uuid,conn uuid,expected bigint,requested text,iss text,sub text,correlation text)
        RETURNS TABLE(status text,name text,base_url text,state text,version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE current_row integration.direct_connections%ROWTYPE;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          IF expected IS NULL OR expected<1 OR requested NOT IN ('active','disabled') OR correlation IS NULL OR length(correlation)=0 THEN
            RAISE EXCEPTION 'DIRECT_CONNECTION_TRANSITION_INVALID' USING ERRCODE='22023';
          END IF;
          SELECT * INTO current_row FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN; END IF;
          IF current_row.version<>expected THEN RETURN QUERY SELECT 'stale'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN; END IF;
          IF requested='disabled' THEN
            PERFORM pg_advisory_xact_lock(hashtextextended(t::text||':'||conn::text,429112));
          END IF;
          IF current_row.state=requested OR (requested='disabled' AND current_row.state<>'active') THEN
            RETURN QUERY SELECT 'conflict'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN;
          END IF;
          IF requested='active' AND (NOT EXISTS (SELECT FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.slot,b.status)=(t,conn,'inbound-hmac','active'))
            OR NOT EXISTS (SELECT FROM integration.direct_event_catalog e WHERE (e.tenant_id,e.connection_id,e.active)=(t,conn,true))
            OR EXISTS (SELECT FROM integration.direct_credential_operations o WHERE (o.tenant_id,o.connection_id)=(t,conn) AND o.state IN ('reserved','retry_required'))) THEN
            RETURN QUERY SELECT 'incomplete'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN;
          END IF;
          UPDATE integration.direct_connections d SET state=requested,version=d.version+1 WHERE (d.tenant_id,d.id)=(t,conn) RETURNING d.* INTO current_row;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,iss,sub,CASE requested WHEN 'active' THEN 'connection.activated' ELSE 'connection.disabled' END,conn,'Connection state changed',correlation);
          RETURN QUERY SELECT 'updated'::text,current_row.name,current_row.base_url,current_row.state,current_row.version;
        END $f$;
        REVOKE ALL ON FUNCTION platform.transition_direct_connection(uuid,uuid,bigint,text,text,text,text) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""

        LOCK TABLE integration.direct_connections IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_connections NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_connections WHERE state<>'draft') OR EXISTS (SELECT FROM audit.entries WHERE action IN ('connection.activated','connection.disabled')) THEN
            RAISE EXCEPTION 'DIRECT_CONNECTION_LIFECYCLE_ROLLBACK_UNSAFE';
          END IF;
        END $f$;
        ALTER TABLE integration.direct_connections FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.transition_direct_connection(uuid,uuid,bigint,text,text,text,text);
        CREATE OR REPLACE FUNCTION platform.claim_direct_credential(t uuid,conn uuid,op uuid,iss text,sub text,fence uuid,correlation uuid)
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
        CREATE OR REPLACE FUNCTION platform.publish_direct_credential(t uuid,conn uuid,op uuid,iss text,sub text,fence uuid,correlation text)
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
        CREATE OR REPLACE FUNCTION platform.retry_direct_credential(t uuid,conn uuid,op uuid,iss text,sub text,fence uuid,correlation uuid)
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
        CREATE OR REPLACE FUNCTION platform.revoke_direct_credential(t uuid,conn uuid,slot_name text,request_key uuid,expected_version bigint,iss text,sub text,correlation text)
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
        CREATE OR REPLACE FUNCTION platform.read_direct_credential_test(t uuid,conn uuid,slot_name text,expected bigint,iss text,sub text)
        RETURNS TABLE(operation_id uuid,request_id uuid,actor_issuer text,actor_subject text,fingerprint bytea)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          RETURN QUERY SELECT o.id,o.idempotency_key,o.actor_issuer,o.actor_subject,o.fingerprint
          FROM integration.direct_connections d
          JOIN integration.direct_credential_bindings b ON (b.tenant_id,b.connection_id)=(d.tenant_id,d.id)
          JOIN integration.direct_credential_operations o ON (o.tenant_id,o.connection_id,o.id)=(b.tenant_id,b.connection_id,b.reference_id)
          WHERE (d.tenant_id,d.id,d.version,d.state)=(t,conn,expected,'draft')
            AND (b.slot,b.status,o.state)=(slot_name,'active','published');
        END $f$;
        CREATE OR REPLACE FUNCTION platform.admit_direct_credential_test(t uuid,conn uuid,iss text,sub text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE now_at timestamptz := clock_timestamp(); total integer; per_connection integer;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          IF conn='00000000-0000-0000-0000-000000000000'::uuid OR NOT EXISTS
            (SELECT FROM integration.direct_connections d WHERE (d.tenant_id,d.id,d.state)=(t,conn,'draft')) THEN
            RETURN false;
          END IF;
          INSERT INTO integration.direct_credential_test_limits AS l(tenant_id,connection_id,started_at,requests)
            VALUES(t,'00000000-0000-0000-0000-000000000000'::uuid,now_at,1)
            ON CONFLICT (tenant_id,connection_id) DO UPDATE SET
              started_at=CASE WHEN l.started_at <= now_at-interval '1 minute' THEN now_at ELSE l.started_at END,
              requests=CASE WHEN l.started_at <= now_at-interval '1 minute' THEN 1 ELSE least(l.requests+1,31) END
            RETURNING requests INTO total;
          INSERT INTO integration.direct_credential_test_limits AS l(tenant_id,connection_id,started_at,requests)
            VALUES(t,conn,now_at,1)
            ON CONFLICT (tenant_id,connection_id) DO UPDATE SET
              started_at=CASE WHEN l.started_at <= now_at-interval '1 minute' THEN now_at ELSE l.started_at END,
              requests=CASE WHEN l.started_at <= now_at-interval '1 minute' THEN 1 ELSE least(l.requests+1,31) END
            RETURNING requests INTO per_connection;
          RETURN total <= 30 AND per_connection <= 5;
        END $f$;
        ALTER TABLE integration.direct_connections DROP CONSTRAINT direct_connections_state_check;
        ALTER TABLE integration.direct_connections ADD CONSTRAINT direct_connections_state_check CHECK(state='draft');
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}}));
        """);
}
