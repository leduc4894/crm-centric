using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201035000_InstallationDisable")]
public sealed class InstallationDisable : Migration
{
    private const string PreviousActions = InitialChallengeDelivery.PriorActions + ",'installation.activated','installation.challenge_restarted'";

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        {{TrustBoundApproval.ApprovalFinalizer(checkExpiry: true)}}
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PreviousActions}},'installation.disabled'));

        CREATE FUNCTION platform.disable_installation(t uuid,i uuid,v bigint,iss text,sub text,c text)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE current_revision bigint; lifecycle text;
        BEGIN
            current_revision := platform.installation_precondition(t,i,iss,sub);
            IF current_revision IS NULL THEN RETURN 'NOT_FOUND'; END IF;
            IF current_revision IS DISTINCT FROM v THEN RETURN 'VERSION_CONFLICT'; END IF;
            SELECT detail->>'state' INTO lifecycle FROM platform.installation_details(t,i,NULL,1,iss,sub);
            IF lifecycle IS NULL OR lifecycle NOT IN ('validated','pending_approval','active','degraded','disabled')
                THEN RETURN 'INSTALLATION_STATE_INVALID'; END IF;
            IF lifecycle <> 'disabled' THEN
                UPDATE integration.installations SET state='disabled',revision=revision+1 WHERE tenant_id=t AND id=i;
                UPDATE integration.credential_bindings SET status='revoked',revoked_at=coalesce(revoked_at,clock_timestamp()),
                    lease_id=NULL,lease_until=NULL WHERE tenant_id=t AND installation_id=i AND status<>'revoked';
                INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                    VALUES(gen_random_uuid(),t,iss,sub,'installation.disabled',i,jsonb_build_object('revision',v+1),c);
            END IF;
            RETURN 'DISABLED';
        END $f$;
        REVOKE ALL ON FUNCTION platform.disable_installation(uuid,uuid,bigint,text,text,text) FROM PUBLIC;
        """);

    // Preserve the expiry fence. The constraint prevents rollback if disable audit history exists.
    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        DROP FUNCTION platform.disable_installation(uuid,uuid,bigint,text,text,text);
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PreviousActions}}));
        """);
}
