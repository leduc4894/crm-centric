using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201037000_RotationChallenge")]
public sealed class RotationChallenge : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        ALTER TABLE integration.installation_challenges ADD COLUMN rotation_parent uuid,
            ADD FOREIGN KEY(tenant_id,installation_id,rotation_parent)
                REFERENCES integration.installation_challenges(tenant_id,installation_id,operation_id);
        CREATE FUNCTION integration.rotation_predecessor_live(t uuid,i uuid,parent uuid,prior uuid)
        RETURNS boolean LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            IF parent IS NULL OR prior IS NULL THEN RETURN false; END IF;
            PERFORM FROM integration.credential_bindings b
                JOIN integration.installation_challenges j ON (j.tenant_id,j.installation_id,j.credential_reference,j.credential_operation)
                    =(b.tenant_id,b.installation_id,b.reference_id,b.operation_id)
                WHERE b.tenant_id=t AND b.installation_id=i AND b.reference_id=prior AND b.status='active' AND b.direction='inbound'
                    AND b.expires_at IS NULL AND b.revoked_at IS NULL AND j.operation_id=parent AND j.status='consumed'
                FOR UPDATE OF b;
            RETURN FOUND;
        END $f$;
        REVOKE ALL ON FUNCTION integration.rotation_predecessor_live(uuid,uuid,uuid,uuid) FROM PUBLIC;
        {{InitialChallengeDelivery.ChallengeAuthority(true)}}
        {{InitialChallengeDelivery.Preparation(true)}}
        {{InitialChallengeDelivery.Activation(true)}}
        {{InitialChallengeDelivery.Restart(true)}}
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{InitialChallengeDelivery.PriorActions}},
            'installation.activated','installation.challenge_restarted','installation.disabled','installation.rotation_requested'));
        {{ReceiptRotation.Confirmation(true)}}
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{InitialChallengeDelivery.PriorActions}},
            'installation.activated','installation.challenge_restarted','installation.disabled'));
        {{ReceiptRotation.Confirmation(false)}}
        {{InitialChallengeDelivery.ChallengeAuthority(false)}}
        {{InitialChallengeDelivery.Preparation(false)}}
        {{InitialChallengeDelivery.Activation(false)}}
        {{InitialChallengeDelivery.Restart(false)}}
        DROP FUNCTION integration.rotation_predecessor_live(uuid,uuid,uuid,uuid);
        ALTER TABLE integration.installation_challenges DROP COLUMN rotation_parent;
        """);
}
