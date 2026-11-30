using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201000200_DelegatedChallengeDeadline")]
public sealed class DelegatedChallengeDeadline : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.check_delegated_challenge_deadline() RETURNS trigger
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE bounds record; observed timestamptz;
        BEGIN
          PERFORM set_config('crm.tenant_id',NEW.tenant_id::text,true);
          SELECT g.expires_at AS delegation_until,w.lease_until,a.approved_at,c.issued_at,c.expires_at AS challenge_until
            INTO bounds FROM platform.activation_challenge_delegations g
            JOIN platform.installation_work w ON (w.tenant_id,w.installation_id,w.id,w.claim_token)=(g.tenant_id,g.installation_id,g.work_id,g.lease)
            JOIN platform.installation_challenges c ON (c.tenant_id,c.installation_id,c.work_id,c.claim_token,c.generation,c.id)=
                (g.tenant_id,g.installation_id,g.work_id,g.lease,g.generation,g.issued)
            JOIN platform.installations i ON (i.tenant_id,i.id,i.active_approval_revision)=(c.tenant_id,c.installation_id,c.approval_revision)
            JOIN platform.installation_approvals a ON (a.tenant_id,a.installation_id,a.approval_revision)=(i.tenant_id,i.id,i.active_approval_revision)
            WHERE g.id=NEW.id AND g.issued=NEW.issued AND w.state='leased' AND i.phase='activating' AND c.consumed_at IS NULL
            FOR SHARE OF g,w,c,i,a;
          IF FOUND THEN
            observed:=clock_timestamp();
            IF observed<bounds.delegation_until AND observed<bounds.lease_until
               AND bounds.approved_at<=observed AND observed<bounds.approved_at+interval '24 hours'
               AND bounds.issued_at<=observed AND observed<bounds.challenge_until THEN RETURN NULL; END IF;
          END IF;
          RAISE check_violation USING MESSAGE='INSTALL_CHALLENGE_DELEGATION_DENIED',CONSTRAINT='activation_challenge_fresh';
        END $f$;
        REVOKE ALL ON FUNCTION platform.check_delegated_challenge_deadline() FROM PUBLIC;
        CREATE CONSTRAINT TRIGGER activation_challenge_fresh AFTER UPDATE ON platform.activation_challenge_delegations
          DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (OLD.issued IS DISTINCT FROM NEW.issued AND NEW.issued IS NOT NULL)
          EXECUTE FUNCTION platform.check_delegated_challenge_deadline();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.activation_challenge_delegations IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN IF EXISTS(SELECT FROM platform.activation_challenge_delegations) THEN RAISE EXCEPTION 'challenge delegation exists; use a forward fix'; END IF; END $b$;
        DROP TRIGGER activation_challenge_fresh ON platform.activation_challenge_delegations;
        DROP FUNCTION platform.check_delegated_challenge_deadline();
        """);
}
