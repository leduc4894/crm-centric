using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201052000_DirectCredentialLedgerHardening")]
public sealed class DirectCredentialLedgerHardening : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        LOCK TABLE integration.direct_credential_operations, integration.direct_credential_bindings IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_credential_operations NO FORCE ROW LEVEL SECURITY;
        DO $m$
        BEGIN
          IF NOT EXISTS (SELECT FROM pg_catalog.pg_attribute WHERE attrelid='integration.direct_credential_operations'::regclass
                         AND attname='expected_version' AND NOT attisdropped) THEN
            IF EXISTS(SELECT FROM integration.direct_credential_operations) THEN
              RAISE EXCEPTION 'DIRECT_CREDENTIAL_UPGRADE_REVIEW_REQUIRED' USING ERRCODE='23514';
            END IF;
            ALTER TABLE integration.direct_credential_operations ADD COLUMN expected_version bigint NOT NULL CHECK(expected_version>0);
          END IF;
        END $m$;
        ALTER TABLE integration.direct_credential_operations FORCE ROW LEVEL SECURITY;
        {{DirectCredentialLedger.ReserveRoutine}}
        {{HardenAcl}}
        """);

    internal const string HardenAcl = """
        DO $acl$
        DECLARE entry record;
        BEGIN
          IF EXISTS (
            SELECT FROM pg_catalog.pg_class r
            CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(r.relacl,pg_catalog.acldefault('r',r.relowner))) a
            WHERE r.oid IN ('integration.direct_credential_operations'::regclass,'integration.direct_credential_bindings'::regclass)
              AND a.grantee<>r.relowner
          ) OR EXISTS (
            SELECT FROM pg_catalog.pg_attribute c JOIN pg_catalog.pg_class r ON r.oid=c.attrelid
            CROSS JOIN LATERAL pg_catalog.aclexplode(c.attacl) a
            WHERE r.oid IN ('integration.direct_credential_operations'::regclass,'integration.direct_credential_bindings'::regclass)
              AND a.grantee<>r.relowner
          ) THEN RAISE EXCEPTION 'DIRECT_CREDENTIAL_ACL_INVALID' USING ERRCODE='42501'; END IF;

          -- No database function or role name is an authority for guessing the app login.
          -- Remove all non-owner grants. The migrator later grants only its configured,
          -- validated application role via DatabaseRoleGrants.ApplyAsync.
          FOR entry IN
            SELECT DISTINCT p.oid::regprocedure AS signature,a.grantee
            FROM pg_catalog.pg_proc p
            CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) a
            WHERE p.oid IN ('platform.reserve_direct_credential(uuid,uuid,text,uuid,bytea,bigint,text,text,text)'::regprocedure,
              'platform.poll_direct_credential(uuid,uuid,uuid,text,text)'::regprocedure,
              'platform.list_direct_credentials(uuid,uuid,text,text)'::regprocedure)
              AND a.grantee<>p.proowner
          LOOP
            IF entry.grantee<>0 AND EXISTS (
                SELECT FROM pg_catalog.pg_auth_members m WHERE m.member=entry.grantee OR m.roleid=entry.grantee
            ) THEN RAISE EXCEPTION 'DIRECT_CREDENTIAL_ACL_INVALID' USING ERRCODE='42501'; END IF;
            EXECUTE pg_catalog.format('REVOKE ALL ON FUNCTION %s FROM %s CASCADE',entry.signature,
              CASE WHEN entry.grantee=0 THEN 'PUBLIC' ELSE pg_catalog.quote_ident((SELECT rolname FROM pg_catalog.pg_roles WHERE oid=entry.grantee)) END);
          END LOOP;
        END $acl$;
        """;

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_credential_operations IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_credential_operations NO FORCE ROW LEVEL SECURITY;
        DO $m$ BEGIN
          IF EXISTS(SELECT FROM integration.direct_credential_operations) THEN
            RAISE EXCEPTION 'DIRECT_CREDENTIAL_ROLLBACK_UNSAFE' USING ERRCODE='23514';
          END IF;
        END $m$;
        ALTER TABLE integration.direct_credential_operations FORCE ROW LEVEL SECURITY;
        -- Keep the immutable version and safety checks in place on downgrade.
        """);
}
