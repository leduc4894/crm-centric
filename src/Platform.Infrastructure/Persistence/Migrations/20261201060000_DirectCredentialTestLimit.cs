using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201060000_DirectCredentialTestLimit")]
public sealed class DirectCredentialTestLimit : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE TABLE integration.direct_credential_test_limits (
          tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
          connection_id uuid NOT NULL,
          started_at timestamptz NOT NULL,
          requests integer NOT NULL CHECK(requests BETWEEN 1 AND 31),
          PRIMARY KEY(tenant_id,connection_id)
        );
        ALTER TABLE integration.direct_credential_test_limits ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_credential_test_limits FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_test_limit_tenant ON integration.direct_credential_test_limits
          USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.direct_credential_test_limits FROM PUBLIC;
        DO $acl$ BEGIN
          IF EXISTS (SELECT FROM pg_catalog.pg_class c
              CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(c.relacl,pg_catalog.acldefault('r',c.relowner))) a
              WHERE c.oid='integration.direct_credential_test_limits'::regclass AND a.grantee<>c.relowner) THEN
            RAISE EXCEPTION 'DIRECT_CREDENTIAL_ACL_INVALID' USING ERRCODE='42501';
          END IF;
        END $acl$;
        CREATE FUNCTION platform.admit_direct_credential_test(t uuid,conn uuid,iss text,sub text)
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
        REVOKE ALL ON FUNCTION platform.admit_direct_credential_test(uuid,uuid,text,text) FROM PUBLIC;
        DO $acl$
        DECLARE item record;
        BEGIN
          IF EXISTS (SELECT FROM pg_catalog.pg_proc p
              CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
              WHERE p.oid='platform.admit_direct_credential_test(uuid,uuid,text,text)'::regprocedure AND a.grantee<>p.proowner) THEN
            RAISE EXCEPTION 'DIRECT_CREDENTIAL_ACL_INVALID' USING ERRCODE='42501';
          END IF;
          FOR item IN SELECT r.rolname,a.is_grantable FROM pg_catalog.pg_proc p
            CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
            JOIN pg_catalog.pg_roles r ON r.oid=a.grantee
            WHERE p.oid='platform.list_direct_credentials(uuid,uuid,text,text)'::regprocedure AND a.grantee<>p.proowner
          LOOP
            EXECUTE format('GRANT EXECUTE ON FUNCTION platform.admit_direct_credential_test(uuid,uuid,text,text) TO %I%s',
              item.rolname,CASE WHEN item.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END);
          END LOOP;
        END $acl$;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("DROP FUNCTION platform.admit_direct_credential_test(uuid,uuid,text,text); DROP TABLE integration.direct_credential_test_limits;");
}
