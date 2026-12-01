using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201020000_InstallationRequests")]
public sealed class InstallationRequests : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE integration.install_requests (
            tenant_id uuid NOT NULL REFERENCES platform.tenants,
            request_key uuid NOT NULL,
            manifest_url text COLLATE "C" NOT NULL CHECK(length(manifest_url) BETWEEN 1 AND 2048 AND manifest_url LIKE 'https://%'),
            installation_id uuid NOT NULL DEFAULT gen_random_uuid(),
            actor_issuer text NOT NULL, actor_subject text NOT NULL,
            submitted_at timestamptz NOT NULL DEFAULT now(),
            PRIMARY KEY(tenant_id,request_key), UNIQUE(tenant_id,installation_id),
            FOREIGN KEY(tenant_id,installation_id) REFERENCES integration.installations DEFERRABLE INITIALLY DEFERRED
        );
        CREATE TABLE integration.discovery_work (
            tenant_id uuid NOT NULL, installation_id uuid NOT NULL,
            status text NOT NULL DEFAULT 'pending' CHECK(status IN ('pending','cancelled','completed','failed')),
            PRIMARY KEY(tenant_id,installation_id),
            FOREIGN KEY(tenant_id,installation_id) REFERENCES integration.install_requests(tenant_id,installation_id)
        );
        ALTER TABLE integration.install_requests ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.install_requests FORCE ROW LEVEL SECURITY;
        CREATE POLICY install_request_tenant ON integration.install_requests
            USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        ALTER TABLE integration.discovery_work ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.discovery_work FORCE ROW LEVEL SECURITY;
        CREATE POLICY discovery_work_tenant ON integration.discovery_work
            USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        CREATE FUNCTION platform.admit_installation(t uuid,k uuid,u text,iss text,sub text) RETURNS uuid
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE i uuid;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RAISE insufficient_privilege; END IF;
            INSERT INTO integration.install_requests(tenant_id,request_key,manifest_url,actor_issuer,actor_subject)
                VALUES(t,k,u,iss,sub) ON CONFLICT(tenant_id,request_key) DO NOTHING RETURNING installation_id INTO i;
            IF FOUND THEN
                INSERT INTO integration.installations(tenant_id,id) VALUES(t,i);
                INSERT INTO integration.discovery_work(tenant_id,installation_id) VALUES(t,i);
            ELSE
                SELECT installation_id INTO i FROM integration.install_requests
                    WHERE tenant_id=t AND request_key=k AND manifest_url=u;
            END IF;
            RETURN i;
        END $f$;
        REVOKE ALL ON FUNCTION platform.admit_installation(uuid,uuid,text,text,text) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE integration.install_requests IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.install_requests NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.install_requests) THEN
                RAISE EXCEPTION 'installation receipts exist; use a forward fix';
            END IF;
        END $f$;
        DROP FUNCTION platform.admit_installation(uuid,uuid,text,text,text);
        DROP TABLE integration.discovery_work, integration.install_requests;
        """);
}
