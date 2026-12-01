using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201051000_DirectCredentialLedger")]
public sealed class DirectCredentialLedger : Migration
{
    private const string PreviousActions = InitialChallengeDelivery.PriorActions +
        ",'installation.activated','installation.challenge_restarted','installation.disabled','installation.rotation_requested','installation.reapproval_requested','connection.created'";

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        CREATE TABLE integration.direct_credential_operations (
            tenant_id uuid NOT NULL,
            connection_id uuid NOT NULL,
            id uuid NOT NULL DEFAULT gen_random_uuid(),
            idempotency_key uuid NOT NULL,
            actor_issuer text NOT NULL,
            actor_subject text NOT NULL,
            slot text NOT NULL CHECK(slot IN ('inbound-hmac','outbound-api-key')),
            fingerprint bytea NOT NULL CHECK(octet_length(fingerprint)=32),
            expected_version bigint NOT NULL CHECK(expected_version>0),
            state text NOT NULL DEFAULT 'reserved' CHECK(state IN ('reserved','published','retry_required','failed','revoked')),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(tenant_id,connection_id,id),
            UNIQUE(tenant_id,connection_id,actor_issuer,actor_subject,slot,idempotency_key),
            FOREIGN KEY(tenant_id,connection_id) REFERENCES integration.direct_connections(tenant_id,id)
        );
        CREATE TABLE integration.direct_credential_bindings (
            tenant_id uuid NOT NULL,
            connection_id uuid NOT NULL,
            slot text NOT NULL CHECK(slot IN ('inbound-hmac','outbound-api-key')),
            version bigint NOT NULL CHECK(version>0),
            reference_id uuid NOT NULL,
            public_key_id text,
            status text NOT NULL CHECK(status IN ('active','revoked')),
            PRIMARY KEY(tenant_id,connection_id,slot,version),
            UNIQUE(tenant_id,connection_id,reference_id),
            FOREIGN KEY(tenant_id,connection_id) REFERENCES integration.direct_connections(tenant_id,id)
        );
        CREATE UNIQUE INDEX direct_credential_one_active ON integration.direct_credential_bindings(tenant_id,connection_id,slot)
            WHERE status='active';
        ALTER TABLE integration.direct_credential_bindings ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_credential_bindings FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_binding_tenant ON integration.direct_credential_bindings
            USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
            WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.direct_credential_bindings FROM PUBLIC;
        CREATE UNIQUE INDEX direct_credential_single_open ON integration.direct_credential_operations(tenant_id,connection_id,slot)
            WHERE state IN ('reserved','retry_required');
        ALTER TABLE integration.direct_credential_operations ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_credential_operations FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_credential_tenant ON integration.direct_credential_operations
            USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
            WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.direct_credential_operations FROM PUBLIC;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PreviousActions}},'connection.credential_reserved'));

        {{ReserveRoutine}}
        CREATE FUNCTION platform.poll_direct_credential(t uuid,conn uuid,op uuid,iss text,sub text)
        RETURNS TABLE(status text,operation_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            PERFORM integration.check_direct_connection_admin(t,iss,sub);
            RETURN QUERY SELECT o.state,o.id FROM integration.direct_credential_operations o
                WHERE (o.tenant_id,o.connection_id,o.id,o.actor_issuer,o.actor_subject)=(t,conn,op,iss,sub);
            IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::uuid; END IF;
        END $f$;
        CREATE FUNCTION platform.list_direct_credentials(t uuid,conn uuid,iss text,sub text)
        RETURNS TABLE(slot text,version bigint,status text,public_key_id text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            PERFORM integration.check_direct_connection_admin(t,iss,sub);
            RETURN QUERY SELECT b.slot,b.version,b.status,b.public_key_id FROM integration.direct_credential_bindings b
                WHERE (b.tenant_id,b.connection_id)=(t,conn) AND b.status='active' ORDER BY b.slot;
        END $f$;
        REVOKE ALL ON FUNCTION platform.reserve_direct_credential(uuid,uuid,text,uuid,bytea,bigint,text,text,text),
            platform.poll_direct_credential(uuid,uuid,uuid,text,text), platform.list_direct_credentials(uuid,uuid,text,text) FROM PUBLIC;
        {{VerifyFreshAcl}}
        """);

    internal const string ReserveRoutine = """
        CREATE OR REPLACE FUNCTION platform.reserve_direct_credential(t uuid,conn uuid,slot_name text,request_key uuid,
            request_fingerprint bytea,expected_version bigint,iss text,sub text,correlation text)
        RETURNS TABLE(status text,operation_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE current_version bigint; prior integration.direct_credential_operations%ROWTYPE; new_id uuid;
        BEGIN
            PERFORM integration.check_direct_connection_admin(t,iss,sub);
            IF slot_name IS NULL OR slot_name NOT IN ('inbound-hmac','outbound-api-key') OR request_key IS NULL
               OR request_key='00000000-0000-0000-0000-000000000000'::uuid
               OR octet_length(request_fingerprint) IS DISTINCT FROM 32 OR expected_version IS NULL OR expected_version < 1
               OR correlation IS NULL OR length(correlation)=0 THEN
                RAISE EXCEPTION 'DIRECT_CREDENTIAL_INVALID' USING ERRCODE='22023';
            END IF;
            SELECT d.version INTO current_version FROM integration.direct_connections d
                WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
            IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::uuid; RETURN; END IF;
            SELECT * INTO prior FROM integration.direct_credential_operations o
                WHERE (o.tenant_id,o.connection_id,o.actor_issuer,o.actor_subject,o.slot,o.idempotency_key)=
                      (t,conn,iss,sub,slot_name,request_key);
            IF FOUND THEN
                IF prior.fingerprint <> request_fingerprint THEN RETURN QUERY SELECT 'conflict'::text,NULL::uuid;
                ELSE RETURN QUERY SELECT prior.state,prior.id; END IF;
                RETURN;
            END IF;
            IF expected_version <> current_version THEN RETURN QUERY SELECT 'stale'::text,NULL::uuid; RETURN; END IF;
            IF EXISTS (SELECT FROM integration.direct_credential_operations o WHERE (o.tenant_id,o.connection_id,o.slot)=(t,conn,slot_name)
                        AND o.state IN ('reserved','retry_required')) THEN
                RETURN QUERY SELECT 'busy'::text,NULL::uuid; RETURN;
            END IF;
            INSERT INTO integration.direct_credential_operations(tenant_id,connection_id,actor_issuer,actor_subject,slot,idempotency_key,fingerprint,expected_version)
                VALUES(t,conn,iss,sub,slot_name,request_key,request_fingerprint,expected_version) RETURNING id INTO new_id;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,iss,sub,'connection.credential_reserved',conn,'Credential operation reserved',correlation);
            RETURN QUERY SELECT 'reserved'::text,new_id;
        END $f$;
        """;

    private const string VerifyFreshAcl = """
        DO $acl$
        BEGIN
          IF EXISTS (
            SELECT FROM pg_catalog.pg_class r
            CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(r.relacl,pg_catalog.acldefault('r',r.relowner))) a
            WHERE r.oid IN ('integration.direct_credential_operations'::regclass,'integration.direct_credential_bindings'::regclass)
              AND a.grantee<>r.relowner
          ) OR EXISTS (
            SELECT FROM pg_catalog.pg_attribute c JOIN pg_catalog.pg_class r ON r.oid=c.attrelid
            CROSS JOIN LATERAL pg_catalog.aclexplode(c.attacl) a
            WHERE r.oid IN ('integration.direct_credential_operations'::regclass,'integration.direct_credential_bindings'::regclass)
              AND a.grantee<>r.relowner
          ) OR EXISTS (
            SELECT FROM pg_catalog.pg_proc p
            CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
            WHERE p.oid IN ('platform.reserve_direct_credential(uuid,uuid,text,uuid,bytea,bigint,text,text,text)'::regprocedure,
              'platform.poll_direct_credential(uuid,uuid,uuid,text,text)'::regprocedure,
              'platform.list_direct_credentials(uuid,uuid,text,text)'::regprocedure) AND a.grantee<>p.proowner
          ) THEN RAISE EXCEPTION 'DIRECT_CREDENTIAL_ACL_INVALID' USING ERRCODE='42501'; END IF;
        END $acl$;
        """;

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        LOCK TABLE integration.direct_credential_operations, integration.direct_credential_bindings IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_credential_operations NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_credential_bindings NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS (SELECT FROM integration.direct_credential_operations) OR EXISTS (SELECT FROM integration.direct_credential_bindings) OR
               EXISTS (SELECT FROM audit.entries WHERE action='connection.credential_reserved') THEN
                RAISE EXCEPTION 'DIRECT_CREDENTIAL_ROLLBACK_UNSAFE';
            END IF;
        END $f$;
        DROP FUNCTION platform.reserve_direct_credential(uuid,uuid,text,uuid,bytea,bigint,text,text,text),
            platform.poll_direct_credential(uuid,uuid,uuid,text,text), platform.list_direct_credentials(uuid,uuid,text,text);
        DROP TABLE integration.direct_credential_operations, integration.direct_credential_bindings;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PreviousActions}}));
        """);
}
