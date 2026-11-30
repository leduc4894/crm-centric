using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201000400_PermanentDelegatedResponseRevocation")]
public sealed class PermanentDelegatedResponseRevocation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.activation_challenge_delegations IN ACCESS EXCLUSIVE MODE;
        -- The old boolean records no history of a previous revocation. Require
        -- fresh enrollment for every previously permitted response inspection.
        UPDATE platform.activation_challenge_delegations SET verify_response=false WHERE verify_response;
        CREATE FUNCTION platform.prevent_activation_response_regrant() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $f$
        BEGIN
          IF NOT OLD.verify_response AND NEW.verify_response THEN
            RAISE check_violation USING MESSAGE='INSTALL_CHALLENGE_NEW_DELEGATION_REQUIRED',CONSTRAINT='activation_response_regrant';
          END IF;
          RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION platform.prevent_activation_response_regrant() FROM PUBLIC;
        CREATE TRIGGER prevent_activation_response_regrant BEFORE UPDATE ON platform.activation_challenge_delegations
          FOR EACH ROW WHEN (OLD.verify_response IS DISTINCT FROM NEW.verify_response)
          EXECUTE FUNCTION platform.prevent_activation_response_regrant();
        ALTER TABLE platform.activation_challenge_delegations ENABLE ALWAYS TRIGGER prevent_activation_response_regrant;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.activation_challenge_delegations IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN IF EXISTS(SELECT FROM platform.activation_challenge_delegations) THEN RAISE EXCEPTION 'challenge delegation exists; use a forward fix'; END IF; END $b$;
        DROP TRIGGER prevent_activation_response_regrant ON platform.activation_challenge_delegations;
        DROP FUNCTION platform.prevent_activation_response_regrant();
        """);
}
