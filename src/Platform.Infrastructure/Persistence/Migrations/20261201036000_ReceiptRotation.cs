using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201036000_ReceiptRotation")]
public sealed class ReceiptRotation : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        CREATE FUNCTION integration.confirm_rotation_key(t uuid,i uuid,r uuid,op uuid,mac bytea,c uuid)
        RETURNS boolean LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE prior uuid; current_reference uuid; binding integration.credential_bindings;
        BEGIN
            IF NOT integration.live_installation_authority(t,i) THEN RETURN false; END IF;
            SELECT j.credential_reference INTO current_reference FROM integration.installations x
                JOIN integration.installation_challenges j ON (j.tenant_id,j.installation_id,j.operation_id)
                    =(x.tenant_id,x.id,x.active_proof_operation)
                WHERE x.tenant_id=t AND x.id=i;
            SELECT * INTO binding FROM integration.credential_bindings b WHERE b.tenant_id=t AND b.installation_id=i
                AND b.reference_id=r AND b.operation_id=op AND b.payload_mac=mac AND b.direction='inbound'
                AND b.predecessor=current_reference AND b.revoked_at IS NULL AND b.expires_at IS NULL
                AND b.status IN ('pending','reconcile','proof_ready') FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            SELECT b.reference_id INTO prior FROM integration.credential_bindings b
                WHERE b.tenant_id=t AND b.installation_id=i AND b.reference_id=binding.predecessor AND b.direction='inbound'
                    AND b.revoked_at IS NULL AND b.expires_at IS NULL AND b.status='active' FOR SHARE;
            IF NOT FOUND THEN RETURN false; END IF;
            IF binding.status='proof_ready' THEN RETURN true; END IF;
            UPDATE integration.credential_bindings SET status='proof_ready',lease_id=NULL,lease_until=NULL,
                proof_confirmed_at=clock_timestamp(),proof_confirmed_by=session_user,proof_confirmation_id=c,proof_storage_version=1
                WHERE tenant_id=t AND reference_id=r;
            RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION integration.confirm_rotation_key(uuid,uuid,uuid,uuid,bytea,uuid) FROM PUBLIC;
        {{ProofKeyEligibility.Definitions(true)}}
        """);

    protected override void Down(MigrationBuilder migrations)
    {
        migrations.Sql(ProofKeyEligibility.Definitions(false, replace: true));
        migrations.Sql("DROP FUNCTION integration.confirm_rotation_key(uuid,uuid,uuid,uuid,bytea,uuid)");
    }
}
