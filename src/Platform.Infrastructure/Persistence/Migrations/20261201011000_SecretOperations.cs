using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201011000_SecretOperations")]
public sealed class SecretOperations : Migration
{
    private const string PriorActions = "'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','secret.binding.created'";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        ALTER TABLE integration.credential_bindings
            ADD COLUMN operation_id uuid,
            ADD COLUMN payload_mac bytea,
            ADD COLUMN lease_id uuid,
            ADD COLUMN lease_until timestamptz,
            ADD UNIQUE(tenant_id,operation_id),
            ADD CHECK ((operation_id IS NULL) = (payload_mac IS NULL) AND octet_length(payload_mac)=32),
            ADD CHECK ((lease_id IS NULL) = (lease_until IS NULL));
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}},
            'secret.binding.activated','secret.binding.reconcile','secret.binding.pending'));

        CREATE FUNCTION platform.secret_intent(t uuid,i uuid,d text,op uuid,mac bytea,iss text,sub text,c uuid)
        RETURNS TABLE(ref uuid,state text,expected_mac bytea)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE r uuid;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE OR NOT EXISTS
                (SELECT FROM integration.installations WHERE tenant_id=t AND id=i) THEN RETURN; END IF;
            -- Serialize first attempts across instances, including attempts with inconsistent scope.
            PERFORM pg_advisory_xact_lock(hashtextextended(t::text || op::text,0));
            SELECT reference_id INTO r FROM integration.credential_bindings WHERE tenant_id=t AND operation_id=op;
            IF r IS NULL AND mac IS NOT NULL THEN
                r := platform.create_secret_binding(t,i,d,op::text,iss,sub,c);
                UPDATE integration.credential_bindings SET operation_id=op,payload_mac=mac WHERE tenant_id=t AND reference_id=r;
            END IF;
            RETURN QUERY SELECT b.reference_id,b.status,b.payload_mac FROM integration.credential_bindings b
                WHERE b.tenant_id=t AND b.installation_id=i AND b.direction=d AND b.operation_id=op FOR UPDATE;
        END $f$;

        CREATE FUNCTION platform.claim_secret_intent(t uuid,i uuid,r uuid,iss text,sub text,fence uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN false; END IF;
            UPDATE integration.credential_bindings SET lease_id=fence,lease_until=clock_timestamp()+interval '30 seconds'
                WHERE tenant_id=t AND installation_id=i AND reference_id=r AND operation_id IS NOT NULL
                  AND status IN ('pending','reconcile') AND (lease_until IS NULL OR lease_until<=clock_timestamp());
            RETURN FOUND;
        END $f$;

        CREATE FUNCTION platform.finish_secret_intent(t uuid,i uuid,r uuid,iss text,sub text,fence uuid,s text,c uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE previous text;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE OR s NOT IN ('active','pending','reconcile') THEN RETURN false; END IF;
            SELECT status INTO previous FROM integration.credential_bindings
                WHERE tenant_id=t AND installation_id=i AND reference_id=r AND lease_id=fence
                    AND lease_until>clock_timestamp() AND status IN ('pending','reconcile') FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            UPDATE integration.credential_bindings SET status=s,lease_id=NULL,lease_until=NULL WHERE tenant_id=t AND reference_id=r;
            IF previous<>s THEN
                INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                    VALUES(gen_random_uuid(),t,iss,sub,'secret.binding.' || CASE s WHEN 'active' THEN 'activated' ELSE s END,r,'{}',c::text);
            END IF;
            RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION platform.secret_intent(uuid,uuid,text,uuid,bytea,text,text,uuid),
            platform.claim_secret_intent(uuid,uuid,uuid,text,text,uuid),
            platform.finish_secret_intent(uuid,uuid,uuid,text,text,uuid,text,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        LOCK TABLE integration.credential_bindings IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.credential_bindings NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.credential_bindings WHERE operation_id IS NOT NULL) THEN
                RAISE EXCEPTION 'secret operations exist; use a forward fix';
            END IF;
        END $f$;
        ALTER TABLE integration.credential_bindings FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.secret_intent(uuid,uuid,text,uuid,bytea,text,text,uuid),
            platform.claim_secret_intent(uuid,uuid,uuid,text,text,uuid),
            platform.finish_secret_intent(uuid,uuid,uuid,text,text,uuid,text,uuid);
        ALTER TABLE integration.credential_bindings DROP COLUMN operation_id,DROP COLUMN payload_mac,DROP COLUMN lease_id,DROP COLUMN lease_until;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}}));
        """);
}
