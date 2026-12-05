using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201010000_IntegrationBindings")]
public sealed class IntegrationBindings : Migration
{
    private const string PriorActions = "'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created'";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        CREATE SCHEMA integration;
        REVOKE ALL ON SCHEMA integration FROM PUBLIC;
        CREATE TABLE integration.installations (
            tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
            id uuid NOT NULL DEFAULT gen_random_uuid(),
            PRIMARY KEY (tenant_id,id), UNIQUE(id)
        );
        CREATE TABLE integration.credential_bindings (
            tenant_id uuid NOT NULL, installation_id uuid NOT NULL,
            direction text NOT NULL CHECK(direction IN ('inbound','outbound')),
            key_id text COLLATE "C" NOT NULL CHECK(key_id ~ '^[A-Za-z0-9_-]{1,64}$'),
            reference_id uuid NOT NULL UNIQUE DEFAULT gen_random_uuid(),
            status text NOT NULL DEFAULT 'pending' CHECK(status IN ('pending','active','reconcile','revoked')),
            PRIMARY KEY (tenant_id,installation_id,direction,key_id),
            FOREIGN KEY (tenant_id,installation_id) REFERENCES integration.installations(tenant_id,id)
        );
        CREATE UNIQUE INDEX inbound_credential_key ON integration.credential_bindings(installation_id,key_id)
            WHERE direction='inbound';
        ALTER TABLE integration.installations ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.installations FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_tenant ON integration.installations
            USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        ALTER TABLE integration.credential_bindings ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.credential_bindings FORCE ROW LEVEL SECURITY;
        CREATE POLICY binding_tenant ON integration.credential_bindings
            USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        CREATE POLICY inbound_key ON integration.credential_bindings FOR SELECT TO CURRENT_USER
            USING(direction='inbound' AND installation_id::text=current_setting('crm.lookup_installation',true)
                AND key_id=current_setting('crm.lookup_key',true));

        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}},'secret.binding.created'));

        CREATE FUNCTION platform.binding_manager(t uuid,iss text,sub text) RETURNS boolean
        LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT t=nullif(current_setting('crm.tenant_id',true),'')::uuid
                AND platform.lock_active_membership(iss,sub,t) AND platform.lock_verified_staff(iss,sub)
                AND EXISTS(SELECT FROM platform.memberships m WHERE m.tenant_id=t AND m.issuer=iss
                    AND m.subject=sub AND m.status='active' AND m.role IN ('owner','admin'))
        $f$;

        CREATE FUNCTION platform.create_secret_binding(t uuid,i uuid,d text,k text,iss text,sub text,correlation uuid)
        RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE ref uuid;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE OR
                NOT EXISTS(SELECT FROM integration.installations WHERE tenant_id=t AND id=i) THEN RETURN NULL; END IF;
            INSERT INTO integration.credential_bindings(tenant_id,installation_id,direction,key_id)
                VALUES(t,i,d,k) RETURNING reference_id INTO ref;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,iss,sub,'secret.binding.created',ref,'{}',correlation::text);
            RETURN ref;
        END $f$;

        CREATE FUNCTION platform.read_secret_binding(t uuid,i uuid,r uuid,iss text,sub text)
        RETURNS TABLE(reference_id uuid,direction text,key_id text,status text)
        LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT b.reference_id,b.direction,b.key_id,b.status FROM integration.credential_bindings b
            WHERE platform.binding_manager(t,iss,sub) AND b.tenant_id=t AND b.installation_id=i AND b.reference_id=r
        $f$;

        CREATE FUNCTION platform.inbound_binding(i uuid,k text) RETURNS TABLE(tenant_id uuid,reference_id uuid,status text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog
            AS $f$
        DECLARE previous_installation text := current_setting('crm.lookup_installation',true);
                previous_key text := current_setting('crm.lookup_key',true);
        BEGIN
            PERFORM set_config('crm.lookup_installation',i::text,true),set_config('crm.lookup_key',k,true);
            RETURN QUERY SELECT b.tenant_id,b.reference_id,b.status FROM integration.credential_bindings b
                WHERE b.installation_id=i AND b.key_id=k AND b.direction='inbound';
            PERFORM set_config('crm.lookup_installation',coalesce(previous_installation,''),true),
                set_config('crm.lookup_key',coalesce(previous_key,''),true);
        END $f$;
        REVOKE ALL ON FUNCTION platform.binding_manager(uuid,text,text),
            platform.create_secret_binding(uuid,uuid,text,text,text,text,uuid),
            platform.read_secret_binding(uuid,uuid,uuid,text,text),platform.inbound_binding(uuid,text) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        LOCK TABLE integration.installations IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.installations NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.installations) THEN
                RAISE EXCEPTION 'integration installations exist; use a forward fix';
            END IF;
        END $f$;
        DROP FUNCTION platform.inbound_binding(uuid,text), platform.read_secret_binding(uuid,uuid,uuid,text,text),
            platform.create_secret_binding(uuid,uuid,text,text,text,text,uuid);
        DROP FUNCTION platform.binding_manager(uuid,text,text);
        DROP TABLE integration.credential_bindings, integration.installations;
        DROP SCHEMA integration;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}}));
        """);
}
