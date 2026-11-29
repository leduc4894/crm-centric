using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Global operator configuration only. No tenant locks or network calls while
// the head is locked; consumers must reread it under their final trust fence.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128600000_IntegrationReceiverTrust")]
public sealed class IntegrationReceiverTrust : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.integration_receiver_trust_head (
          singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton),revision bigint NOT NULL DEFAULT 0,
          snapshot bytea,content_hash bytea,
          CHECK((revision=0 AND snapshot IS NULL AND content_hash IS NULL) OR
            (revision>0 AND snapshot IS NOT NULL AND octet_length(snapshot) BETWEEN 1 AND 262144 AND content_hash IS NOT NULL AND octet_length(content_hash)=32))
        );
        INSERT INTO platform.integration_receiver_trust_head(singleton) VALUES(true);
        CREATE TABLE platform.integration_receiver_trust_history (
          revision bigint PRIMARY KEY,snapshot bytea NOT NULL,content_hash bytea NOT NULL CHECK(octet_length(content_hash)=32),
          actor_role text NOT NULL,correlation_id uuid NOT NULL,created_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        REVOKE ALL ON platform.integration_receiver_trust_head,platform.integration_receiver_trust_history FROM PUBLIC;
        CREATE FUNCTION platform.lock_integration_receiver_trust()
        RETURNS TABLE(snapshot bytea,revision bigint,content_hash bytea) LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS $f$
          SELECT h.snapshot,h.revision,h.content_hash FROM platform.integration_receiver_trust_head h WHERE h.singleton AND h.snapshot IS NOT NULL FOR SHARE
        $f$;
        CREATE FUNCTION platform.replace_integration_receiver_trust(p_snapshot bytea,p_expected bigint,p_correlation uuid)
        RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_revision bigint; v_hash bytea;
        BEGIN
          IF session_user<>current_user OR session_user<>(SELECT pg_get_userbyid(nspowner) FROM pg_namespace WHERE nspname='platform') THEN RAISE insufficient_privilege; END IF;
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR p_snapshot IS NULL OR octet_length(p_snapshot) NOT BETWEEN 1 AND 262144 OR p_expected IS NULL OR p_expected<0
            OR p_correlation IS NULL OR p_correlation='00000000-0000-0000-0000-000000000000'::uuid THEN RETURN NULL; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          v_hash:=sha256(p_snapshot);
          UPDATE platform.integration_receiver_trust_head SET revision=revision+1,snapshot=p_snapshot,content_hash=v_hash WHERE singleton AND revision=p_expected RETURNING revision INTO v_revision;
          IF NOT FOUND THEN RETURN NULL; END IF;
          INSERT INTO platform.integration_receiver_trust_history(revision,snapshot,content_hash,actor_role,correlation_id) VALUES(v_revision,p_snapshot,v_hash,session_user,p_correlation);
          RETURN v_revision;
        END $f$;
        REVOKE ALL ON FUNCTION platform.lock_integration_receiver_trust(),platform.replace_integration_receiver_trust(bytea,bigint,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'receiver trust downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.integration_receiver_trust_head,platform.integration_receiver_trust_history IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN
          IF EXISTS(SELECT FROM platform.integration_receiver_trust_history) OR EXISTS(SELECT FROM platform.integration_receiver_trust_head WHERE snapshot IS NOT NULL) THEN
            RAISE EXCEPTION 'receiver trust data exists; use a forward fix'; END IF;
        END $b$;
        DROP FUNCTION platform.lock_integration_receiver_trust();
        DROP FUNCTION platform.replace_integration_receiver_trust(bytea,bigint,uuid);
        DROP TABLE platform.integration_receiver_trust_history;
        DROP TABLE platform.integration_receiver_trust_head;
        """);
}
