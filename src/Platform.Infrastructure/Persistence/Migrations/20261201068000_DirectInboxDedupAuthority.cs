using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201068000_DirectInboxDedupAuthority")]
public sealed class DirectInboxDedupAuthority : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE TABLE integration.direct_inbox_dedup_authority (
          singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
          key_version integer NOT NULL CHECK (key_version = 1),
          fingerprint bytea NOT NULL CHECK (octet_length(fingerprint) = 32)
        );
        REVOKE ALL ON integration.direct_inbox_dedup_authority FROM PUBLIC;
        CREATE FUNCTION platform.protect_direct_inbox_dedup_authority() RETURNS trigger
          LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          RAISE EXCEPTION 'DIRECT_INBOX_DEDUP_AUTHORITY_IMMUTABLE';
        END $f$;
        CREATE TRIGGER direct_inbox_dedup_authority_immutable
          BEFORE UPDATE OR DELETE OR TRUNCATE ON integration.direct_inbox_dedup_authority
          FOR EACH STATEMENT EXECUTE FUNCTION platform.protect_direct_inbox_dedup_authority();
        CREATE FUNCTION platform.read_direct_inbox_dedup_authority()
          RETURNS TABLE(key_version integer, fingerprint bytea)
          LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog AS $f$
          SELECT a.key_version, a.fingerprint FROM integration.direct_inbox_dedup_authority a WHERE a.singleton
        $f$;
        REVOKE ALL ON FUNCTION platform.read_direct_inbox_dedup_authority() FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_inbox_dedup_authority) THEN
            RAISE EXCEPTION 'DIRECT_INBOX_DEDUP_AUTHORITY_RETAINS_KEY';
          END IF;
        END $f$;
        DROP FUNCTION platform.read_direct_inbox_dedup_authority();
        DROP TABLE integration.direct_inbox_dedup_authority;
        DROP FUNCTION platform.protect_direct_inbox_dedup_authority();
        """);
}
