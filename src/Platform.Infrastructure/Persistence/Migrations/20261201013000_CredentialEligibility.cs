using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201013000_CredentialEligibility")]
public sealed class CredentialEligibility : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        {{ReadBinding(true)}}

        CREATE FUNCTION platform.quarantine_lost_predecessor(t uuid,i uuid,r uuid,iss text,sub text,fence uuid,c uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE prior uuid;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN false; END IF;
            SELECT b.predecessor INTO prior FROM integration.credential_bindings b
                WHERE b.tenant_id=t AND b.installation_id=i AND b.reference_id=r AND b.lease_id=fence
                    AND b.lease_until>clock_timestamp() AND b.status IN ('pending','reconcile') FOR UPDATE;
            IF prior IS NULL THEN RETURN false; END IF;
            -- Hold the predecessor stable through the caller's activation transaction.
            PERFORM FROM integration.credential_bindings WHERE tenant_id=t AND installation_id=i AND reference_id=prior
                AND status='active' AND revoked_at IS NULL AND expires_at IS NULL FOR UPDATE;
            IF FOUND THEN RETURN false; END IF;
            UPDATE integration.credential_bindings SET status='quarantined',lease_id=NULL,lease_until=NULL
                WHERE tenant_id=t AND installation_id=i AND reference_id=r;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,iss,sub,'secret.binding.quarantined',r,'{"reasonToken":"ROTATION_PREDECESSOR_LOST"}',c::text);
            RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION platform.quarantine_lost_predecessor(uuid,uuid,uuid,text,text,uuid,uuid) FROM PUBLIC;
        """);

    private static string ReadBinding(bool effective) => $$"""
        CREATE OR REPLACE FUNCTION platform.read_secret_binding(t uuid,i uuid,r uuid,iss text,sub text)
        RETURNS TABLE(reference_id uuid,direction text,key_id text,status text)
        LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT b.reference_id,b.direction,b.key_id,
                {{(effective ? "CASE WHEN b.status='active' AND b.expires_at<=clock_timestamp() THEN 'expired' ELSE b.status END" : "b.status")}}
            FROM integration.credential_bindings b
            WHERE platform.binding_manager(t,iss,sub) AND b.tenant_id=t AND b.installation_id=i AND b.reference_id=r
            {{(effective ? "FOR SHARE" : "")}}
        $f$;
        """;

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        {{ReadBinding(false)}}
        DROP FUNCTION platform.quarantine_lost_predecessor(uuid,uuid,uuid,text,text,uuid,uuid);
        """);
}
