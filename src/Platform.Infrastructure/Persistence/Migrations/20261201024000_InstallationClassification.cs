using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201024000_InstallationClassification")]
public sealed class InstallationClassification : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE OR REPLACE FUNCTION platform.installation_details(t uuid, target uuid, after_id uuid, max_rows integer, iss text, sub text)
        RETURNS TABLE(revision bigint, detail jsonb) LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT i.revision, CASE
                WHEN snap.manifest IS NOT NULL AND (i.state='discovered'
                    OR jsonb_typeof(m.data->'moduleId') IS DISTINCT FROM 'string'
                    OR jsonb_typeof(m.data->'version') IS DISTINCT FROM 'string'
                    OR EXISTS (
                        SELECT FROM (VALUES (m.data->'permissions'),(to_jsonb(i.granted_scopes))) AS a(scopes)
                        WHERE CASE WHEN jsonb_typeof(a.scopes)='array' THEN EXISTS (
                            SELECT FROM jsonb_array_elements(a.scopes) AS s(value)
                            WHERE jsonb_typeof(s.value)<>'string' OR (s.value #>> '{}') COLLATE "C" !~ '^[a-z][a-zA-Z0-9.-]{0,127}$'
                        ) ELSE true END
                    )) THEN NULL
                WHEN snap.manifest IS NOT NULL THEN jsonb_build_object('id',i.id,'state',i.state,'moduleId',m.data->>'moduleId',
                    'version',m.data->>'version','manifestHash',encode(i.candidate_hash,'hex'),'requestedScopes',m.data->'permissions',
                    'grantedScopes',i.granted_scopes,'lastHealthAt',NULL)
                WHEN i.state='uninstalled' AND w.installation_id IS NOT NULL THEN jsonb_build_object('id',i.id,'state',i.state)
                WHEN w.status='failed' THEN jsonb_build_object('id',i.id,'state','discovery_failed',
                    'reasonToken',w.failure_reason,'correlationId',w.failure_correlation)
                WHEN i.state='discovered' AND w.installation_id IS NOT NULL THEN jsonb_build_object('id',i.id,'state',i.state)
                ELSE NULL END
            FROM integration.installations i LEFT JOIN integration.manifest_snapshots snap
                ON (snap.tenant_id,snap.installation_id,snap.manifest_hash)=(i.tenant_id,i.id,i.candidate_hash)
            LEFT JOIN integration.discovery_work w ON (w.tenant_id,w.installation_id)=(i.tenant_id,i.id)
            CROSS JOIN LATERAL (SELECT convert_from(snap.manifest,'UTF8')::jsonb AS data) m
            WHERE i.tenant_id=t AND (target IS NULL OR i.id=target) AND (after_id IS NULL OR i.id>after_id)
                AND platform.binding_manager(t,iss,sub)
            ORDER BY i.id LIMIT least(max_rows,101)
        $f$;
        CREATE OR REPLACE FUNCTION platform.uninstall_with_revision(t uuid,i uuid,v bigint,iss text,sub text,c text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF platform.installation_precondition(t,i,iss,sub) IS DISTINCT FROM v OR v IS NULL THEN RETURN false; END IF;
            IF NOT EXISTS(SELECT FROM platform.installation_details(t,i,NULL,1,iss,sub) WHERE detail IS NOT NULL)
                THEN RAISE EXCEPTION 'INSTALL_REQUEST_UNAVAILABLE'; END IF;
            UPDATE integration.installations SET state='uninstalled',revision=revision+1
                WHERE tenant_id=t AND id=i AND state<>'uninstalled';
            IF FOUND THEN
                UPDATE integration.discovery_work SET status='cancelled' WHERE tenant_id=t AND installation_id=i AND status='pending';
                UPDATE integration.credential_bindings SET status='revoked',lease_id=NULL,lease_until=NULL
                    WHERE tenant_id=t AND installation_id=i AND status<>'revoked';
                INSERT INTO integration.installation_uninstalls VALUES(t,i,v+1,iss,sub,c,now());
            END IF;
            RETURN true;
        END $f$;
        """);

    // Keep these stricter definitions on downgrade. Migration 210 owns and removes both routines.
    protected override void Down(MigrationBuilder migrations) { }
}
