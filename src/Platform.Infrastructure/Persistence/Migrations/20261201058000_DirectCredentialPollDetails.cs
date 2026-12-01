using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201058000_DirectCredentialPollDetails")]
public sealed class DirectCredentialPollDetails : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE FUNCTION platform.poll_direct_credential_details(t uuid,conn uuid,op uuid,iss text,sub text)
        RETURNS TABLE(status text,operation_id uuid,reason_token text,status_correlation uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          RETURN QUERY SELECT o.state,o.id,o.reason_token,o.status_correlation
            FROM integration.direct_credential_operations o
            WHERE (o.tenant_id,o.connection_id,o.id,o.actor_issuer,o.actor_subject)=(t,conn,op,iss,sub);
          IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::uuid,NULL::text,NULL::uuid; END IF;
        END $f$;
        REVOKE ALL ON FUNCTION platform.poll_direct_credential_details(uuid,uuid,uuid,text,text) FROM PUBLIC;
        DO $acl$
        DECLARE item record;
        BEGIN
          IF EXISTS (SELECT FROM pg_catalog.pg_proc p
              CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
              WHERE p.oid='platform.poll_direct_credential_details(uuid,uuid,uuid,text,text)'::regprocedure AND a.grantee<>p.proowner) THEN
            RAISE EXCEPTION 'DIRECT_CREDENTIAL_ACL_INVALID' USING ERRCODE='42501';
          END IF;
          FOR item IN SELECT r.rolname,a.is_grantable FROM pg_catalog.pg_proc p
            CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
            JOIN pg_catalog.pg_roles r ON r.oid=a.grantee
            WHERE p.oid='platform.poll_direct_credential(uuid,uuid,uuid,text,text)'::regprocedure AND a.grantee<>p.proowner
          LOOP
            EXECUTE format('GRANT EXECUTE ON FUNCTION platform.poll_direct_credential_details(uuid,uuid,uuid,text,text) TO %I%s',
              item.rolname,CASE WHEN item.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END);
          END LOOP;
        END $acl$;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("DROP FUNCTION platform.poll_direct_credential_details(uuid,uuid,uuid,text,text);");
}
