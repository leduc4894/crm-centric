using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201067000_DirectInboundBindingLookup")]
public sealed class DirectInboundBindingLookup : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE INDEX direct_inbound_lookup_idx ON integration.direct_credential_bindings(connection_id,public_key_id)
          WHERE slot='inbound-hmac' AND status='active';
        CREATE POLICY direct_inbound_lookup ON integration.direct_credential_bindings FOR SELECT
        USING (slot='inbound-hmac' AND connection_id::text=current_setting('crm.direct_lookup_connection',true)
          AND public_key_id=current_setting('crm.direct_lookup_key',true));
        CREATE FUNCTION platform.lookup_direct_inbound_binding(conn uuid,key_id text)
        RETURNS TABLE(tenant_id uuid,reference_id uuid,credential_version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE prior_conn text:=current_setting('crm.direct_lookup_connection',true);
          prior_key text:=current_setting('crm.direct_lookup_key',true); prior_t text:=current_setting('crm.tenant_id',true);
          tenants uuid[]; refs uuid[]; versions bigint[];
        BEGIN
          IF conn IS NULL OR key_id IS NULL OR key_id !~ '^[A-Za-z0-9_-]{1,64}$' THEN RETURN; END IF;
          PERFORM set_config('crm.direct_lookup_connection',conn::text,true),set_config('crm.direct_lookup_key',key_id,true),set_config('crm.tenant_id','',true);
          SELECT array_agg(b.tenant_id),array_agg(b.reference_id),array_agg(b.version)
          INTO tenants,refs,versions FROM (
            SELECT c.tenant_id,c.reference_id,c.version FROM integration.direct_credential_bindings c
            WHERE c.connection_id=conn AND c.public_key_id=key_id AND c.slot='inbound-hmac' AND c.status='active'
            LIMIT 2
          ) b;
          PERFORM set_config('crm.direct_lookup_connection',coalesce(prior_conn,''),true),set_config('crm.direct_lookup_key',coalesce(prior_key,''),true);
          IF coalesce(array_length(tenants,1),0)<>1 THEN
            PERFORM set_config('crm.tenant_id',coalesce(prior_t,''),true); RETURN;
          END IF;
          PERFORM set_config('crm.tenant_id',tenants[1]::text,true);
          IF EXISTS (SELECT FROM integration.direct_connections d JOIN integration.direct_credential_operations o
            ON (o.tenant_id,o.connection_id)=(d.tenant_id,d.id)
            WHERE (d.tenant_id,d.id,d.state,o.id,o.slot,o.state)=(tenants[1],conn,'active',refs[1],'inbound-hmac','published')) THEN
              tenant_id:=tenants[1]; reference_id:=refs[1]; credential_version:=versions[1]; RETURN NEXT;
          END IF;
          PERFORM set_config('crm.tenant_id',coalesce(prior_t,''),true);
        END $f$;
        REVOKE ALL ON FUNCTION platform.lookup_direct_inbound_binding(uuid,text) FROM PUBLIC;
        DO $acl$
        DECLARE item record;
        BEGIN
          FOR item IN SELECT r.rolname,a.is_grantable FROM pg_catalog.pg_proc p
            CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
            JOIN pg_catalog.pg_roles r ON r.oid=a.grantee
            WHERE p.oid='platform.inbound_binding(uuid,text)'::regprocedure AND a.grantee<>p.proowner
          LOOP
            EXECUTE format('GRANT EXECUTE ON FUNCTION platform.lookup_direct_inbound_binding(uuid,text) TO %I%s',
              item.rolname,CASE WHEN item.is_grantable THEN ' WITH GRANT OPTION' ELSE '' END);
          END LOOP;
        END $acl$;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DROP FUNCTION platform.lookup_direct_inbound_binding(uuid,text);
        DROP POLICY direct_inbound_lookup ON integration.direct_credential_bindings;
        DROP INDEX integration.direct_inbound_lookup_idx;
        """);
}
