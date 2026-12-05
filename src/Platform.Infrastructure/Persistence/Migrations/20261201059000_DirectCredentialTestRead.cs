using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201059000_DirectCredentialTestRead")]
public sealed class DirectCredentialTestRead : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE FUNCTION platform.read_direct_credential_test(t uuid,conn uuid,slot_name text,expected bigint,iss text,sub text)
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
        REVOKE ALL ON FUNCTION platform.read_direct_credential_test(uuid,uuid,text,bigint,text,text) FROM PUBLIC;
        DO $acl$
        DECLARE item record;
        BEGIN
          IF EXISTS (SELECT FROM pg_catalog.pg_proc p
              CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
              WHERE p.oid='platform.read_direct_credential_test(uuid,uuid,text,bigint,text,text)'::regprocedure AND a.grantee<>p.proowner) THEN
            RAISE EXCEPTION 'DIRECT_CREDENTIAL_ACL_INVALID' USING ERRCODE='42501';
          END IF;
          FOR item IN SELECT r.rolname,a.is_grantable FROM pg_catalog.pg_proc p
            CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
            JOIN pg_catalog.pg_roles r ON r.oid=a.grantee
            WHERE p.oid='platform.list_direct_credentials(uuid,uuid,text,text)'::regprocedure AND a.grantee<>p.proowner
          LOOP
            EXECUTE format('GRANT EXECUTE ON FUNCTION platform.read_direct_credential_test(uuid,uuid,text,bigint,text,text) TO %I%s',
              item.rolname,CASE WHEN item.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END);
          END LOOP;
        END $acl$;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("DROP FUNCTION platform.read_direct_credential_test(uuid,uuid,text,bigint,text,text);");
}
