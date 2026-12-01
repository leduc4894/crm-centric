using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201049000_DirectConnections")]
public sealed class DirectConnections : Migration
{
    private const string PreviousActions = InitialChallengeDelivery.PriorActions +
        ",'installation.activated','installation.challenge_restarted','installation.disabled','installation.rotation_requested','installation.reapproval_requested'";

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        CREATE TABLE integration.direct_connections (
            tenant_id uuid NOT NULL REFERENCES platform.tenants(id),
            id uuid NOT NULL DEFAULT gen_random_uuid(),
            name text NOT NULL CHECK (length(name) BETWEEN 1 AND 128 AND name ~ '[^[:space:]]'),
            base_url text NOT NULL CHECK (length(base_url) <= 2048 AND base_url ~ '^https://[^/@?#[:space:]]+(/[^?#[:space:]]*)?$'),
            state text NOT NULL DEFAULT 'draft' CHECK (state='draft'),
            version bigint NOT NULL DEFAULT 1 CHECK (version > 0),
            PRIMARY KEY(tenant_id,id)
        );
        ALTER TABLE integration.direct_connections ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_connections FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_connection_tenant ON integration.direct_connections
            USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PreviousActions}},'connection.created'));

        CREATE FUNCTION integration.check_direct_connection_access(t uuid,iss text,sub text,require_admin boolean) RETURNS void
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid
                OR NOT platform.lock_active_membership(iss,sub,t) OR NOT platform.lock_verified_staff(iss,sub)
                OR (require_admin AND NOT EXISTS (SELECT FROM platform.memberships m WHERE m.tenant_id=t AND m.issuer=iss
                    AND m.subject=sub AND m.status='active' AND m.role IN ('owner','admin'))) THEN
                RAISE insufficient_privilege;
            END IF;
        END $f$;
        CREATE FUNCTION platform.create_direct_connection(t uuid,n text,u text,iss text,sub text,c text) RETURNS uuid
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE i uuid;
        BEGIN
            PERFORM integration.check_direct_connection_access(t,iss,sub,true);
            INSERT INTO integration.direct_connections(tenant_id,name,base_url) VALUES(t,n,u) RETURNING id INTO i;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,iss,sub,'connection.created',i,'Draft connection created',c);
            RETURN i;
        END $f$;
        CREATE FUNCTION platform.read_direct_connection(t uuid,i uuid,iss text,sub text)
        RETURNS TABLE(name text,base_url text,state text,version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            PERFORM integration.check_direct_connection_access(t,iss,sub,false);
            RETURN QUERY SELECT d.name,d.base_url,d.state,d.version FROM integration.direct_connections d
                WHERE (d.tenant_id,d.id)=(t,i);
        END $f$;
        REVOKE ALL ON integration.direct_connections FROM PUBLIC;
        REVOKE ALL ON FUNCTION integration.check_direct_connection_access(uuid,text,text,boolean),
            platform.create_direct_connection(uuid,text,text,text,text,text),
            platform.read_direct_connection(uuid,uuid,text,text) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        LOCK TABLE integration.direct_connections IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_connections NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS (SELECT FROM integration.direct_connections) OR EXISTS (SELECT FROM audit.entries WHERE action='connection.created') THEN
                RAISE EXCEPTION 'DIRECT_CONNECTION_ROLLBACK_UNSAFE';
            END IF;
        END $f$;
        DROP FUNCTION platform.create_direct_connection(uuid,text,text,text,text,text),
            platform.read_direct_connection(uuid,uuid,text,text),integration.check_direct_connection_access(uuid,text,text,boolean);
        DROP TABLE integration.direct_connections;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PreviousActions}}));
        """);
}
