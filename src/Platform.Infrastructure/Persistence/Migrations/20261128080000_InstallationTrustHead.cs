using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Synchronization/storage only: opaque bytes are not validated authorization evidence.
// No production role is granted either function and no network path uses this head.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128080000_InstallationTrustHead")]
public sealed class InstallationTrustHead : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.installation_trust_head (
          singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton), revision bigint NOT NULL CHECK(revision >= 0),
          snapshot bytea, CHECK ((revision=0 AND snapshot IS NULL) OR (revision>0 AND snapshot IS NOT NULL AND octet_length(snapshot) BETWEEN 1 AND 1048576))
        );
        INSERT INTO platform.installation_trust_head(singleton,revision) VALUES(true,0);
        CREATE TABLE platform.installation_trust_history (
          revision bigint PRIMARY KEY, actor_role name NOT NULL, correlation_id uuid NOT NULL, changed_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        REVOKE ALL ON platform.installation_trust_head,platform.installation_trust_history FROM PUBLIC;
        CREATE FUNCTION platform.lock_installation_trust()
        RETURNS TABLE(revision bigint,snapshot bytea) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'trust lock requires read committed isolation'; END IF;
          RETURN QUERY SELECT h.revision,h.snapshot FROM platform.installation_trust_head h WHERE h.singleton AND h.snapshot IS NOT NULL FOR SHARE;
        END $f$;
        CREATE FUNCTION platform.replace_installation_trust(p_snapshot bytea,p_correlation uuid,p_expected bigint)
        RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_revision bigint;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'trust update requires read committed isolation'; END IF;
          IF p_snapshot IS NULL OR octet_length(p_snapshot) NOT BETWEEN 1 AND 1048576 OR p_correlation IS NULL OR p_expected IS NULL OR p_expected < 0 THEN
            RAISE EXCEPTION 'invalid trust snapshot';
          END IF;
          SELECT h.revision INTO v_revision FROM platform.installation_trust_head h WHERE h.singleton FOR UPDATE;
          IF NOT FOUND OR v_revision<>p_expected THEN RAISE EXCEPTION 'trust revision conflict'; END IF;
          v_revision := v_revision+1;
          UPDATE platform.installation_trust_head SET revision=v_revision,snapshot=p_snapshot WHERE singleton;
          INSERT INTO platform.installation_trust_history(revision,actor_role,correlation_id) VALUES(v_revision,session_user,p_correlation);
          RETURN v_revision;
        END $f$;
        REVOKE ALL ON FUNCTION platform.lock_installation_trust(),platform.replace_installation_trust(bytea,uuid,bigint) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'trust downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_trust_head,platform.installation_trust_history IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN IF EXISTS(SELECT FROM platform.installation_trust_history) THEN RAISE EXCEPTION 'trust history exists; use a forward fix'; END IF; END $b$;
        DROP FUNCTION platform.replace_installation_trust(bytea,uuid,bigint);
        DROP FUNCTION platform.lock_installation_trust();
        DROP TABLE platform.installation_trust_history;
        DROP TABLE platform.installation_trust_head;
        """);
}
