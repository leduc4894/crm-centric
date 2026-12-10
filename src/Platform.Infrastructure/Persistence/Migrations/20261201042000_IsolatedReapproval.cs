using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201042000_IsolatedReapproval")]
public sealed class IsolatedReapproval : Migration
{
    private const string Signature = "platform.commit_install_approval(uuid,uuid,bigint,text,text,bytea,text[],text,text,bytea,bytea,text,text,bigint,bytea,bytea,uuid)";
    private const string VerifierCheck = $"""
        IF NOT has_function_privilege(session_user,'{Signature}','EXECUTE') THEN
            RAISE EXCEPTION 'REAPPROVAL_AUTHORITY_DENIED' USING ERRCODE='42501';
        END IF;
        """;

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        {{InstallationReapproval.RequestFunction(VerifierCheck)}}
        CREATE FUNCTION platform.reapproval_result(t uuid,i uuid,iss text,sub text)
        RETURNS TABLE(manifest bytea,sidecar bytea,source text,origin text,module text,signing_key text,public_key bytea,
            fingerprint bytea,anchor_revision bigint,revision bigint,detail jsonb)
        LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT e.*,d.revision,d.detail FROM platform.installation_details(t,i,NULL,1,iss,sub) d
                CROSS JOIN LATERAL platform.reapproval_evidence(t,i,d.revision,iss,sub) e
            WHERE has_function_privilege(session_user,'{{Signature}}','EXECUTE')
        $f$;
        DO $acl$
        DECLARE grant_row record;
        BEGIN
            FOR grant_row IN
                SELECT DISTINCT p.oid::regprocedure AS signature, r.rolname
                FROM pg_proc p CROSS JOIN LATERAL aclexplode(p.proacl) a
                LEFT JOIN pg_roles r ON r.oid=a.grantee
                WHERE p.pronamespace='platform'::regnamespace AND p.proname IN
                    ('request_installation_reapproval','reapproval_evidence','reapproval_result') AND a.grantee<>p.proowner
            LOOP
                EXECUTE format('REVOKE ALL ON FUNCTION %s FROM %s CASCADE',grant_row.signature,
                    coalesce(quote_ident(grant_row.rolname),'PUBLIC'));
            END LOOP;
        END $acl$;
        REVOKE ALL ON FUNCTION platform.reapproval_result(uuid,uuid,text,text) FROM PUBLIC;
        """);

    // Keep the authenticated verifier check and restrictive ACLs when rolling back the HTTP service.
    protected override void Down(MigrationBuilder migrations) =>
        migrations.Sql("DROP FUNCTION platform.reapproval_result(uuid,uuid,text,text)");
}
