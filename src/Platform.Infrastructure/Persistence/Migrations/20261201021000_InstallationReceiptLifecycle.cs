using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201021000_InstallationReceiptLifecycle")]
public sealed class InstallationReceiptLifecycle : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        ALTER TABLE integration.discovery_work ADD COLUMN failure_reason text, ADD COLUMN failure_correlation text,
            ADD CHECK ((status='failed') = (failure_reason IS NOT NULL AND failure_correlation IS NOT NULL)),
            ADD CHECK(failure_reason ~ '^[A-Z][A-Z0-9_]+$' AND length(failure_correlation) BETWEEN 1 AND 128);
        CREATE TABLE integration.installation_uninstalls (
            tenant_id uuid NOT NULL, installation_id uuid NOT NULL, revision bigint NOT NULL,
            actor_issuer text NOT NULL, actor_subject text NOT NULL, correlation_id text NOT NULL,
            committed_at timestamptz NOT NULL DEFAULT now(), PRIMARY KEY(tenant_id,installation_id),
            FOREIGN KEY(tenant_id,installation_id) REFERENCES integration.installations
        );
        ALTER TABLE integration.installation_uninstalls ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.installation_uninstalls FORCE ROW LEVEL SECURITY;
        CREATE POLICY uninstall_tenant ON integration.installation_uninstalls
            USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        CREATE FUNCTION platform.installation_details(t uuid, target uuid, after_id uuid, max_rows integer, iss text, sub text)
        RETURNS TABLE(revision bigint, detail jsonb) LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT i.revision, CASE
                WHEN snap.manifest IS NOT NULL AND i.state='discovered' THEN NULL
                WHEN snap.manifest IS NOT NULL THEN jsonb_build_object('id',i.id,'state',i.state,'moduleId',m.data->>'moduleId',
                    'version',m.data->>'version','manifestHash',encode(i.candidate_hash,'hex'),'requestedScopes',m.data->'permissions',
                    'grantedScopes',i.granted_scopes,'lastHealthAt',NULL)
                WHEN i.state='uninstalled' THEN jsonb_build_object('id',i.id,'state',i.state)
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
        CREATE FUNCTION platform.installation_precondition(t uuid,i uuid,iss text,sub text) RETURNS bigint
        LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT revision FROM integration.installations WHERE tenant_id=t AND id=i
                AND platform.binding_manager(t,iss,sub) FOR UPDATE
        $f$;
        CREATE FUNCTION platform.uninstall_with_revision(t uuid,i uuid,v bigint,iss text,sub text,c text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF platform.installation_precondition(t,i,iss,sub) IS DISTINCT FROM v OR v IS NULL THEN RETURN false; END IF;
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
        CREATE FUNCTION integration.check_installation_binding() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            IF (SELECT state FROM integration.installations WHERE tenant_id=NEW.tenant_id AND id=NEW.installation_id FOR SHARE)='uninstalled' THEN RAISE EXCEPTION 'INSTALLATION_STATE_INVALID' USING ERRCODE='23514'; END IF;
            RETURN NEW;
        END $f$;
        CREATE TRIGGER check_installation_binding BEFORE INSERT ON integration.credential_bindings
            FOR EACH ROW EXECUTE FUNCTION integration.check_installation_binding();
        REVOKE ALL ON FUNCTION platform.installation_details(uuid,uuid,uuid,integer,text,text),
            platform.installation_precondition(uuid,uuid,text,text), platform.uninstall_with_revision(uuid,uuid,bigint,text,text,text),
            integration.check_installation_binding() FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.install_requests IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.install_requests NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.install_requests) THEN RAISE EXCEPTION 'retain installed receipt read surface'; END IF;
        END $f$;
        ALTER TABLE integration.install_requests FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.installation_uninstalls NO FORCE ROW LEVEL SECURITY;
        LOCK TABLE integration.installation_uninstalls IN ACCESS EXCLUSIVE MODE;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.installation_uninstalls) THEN RAISE EXCEPTION 'retain uninstall history'; END IF;
        END $f$;
        DROP FUNCTION platform.uninstall_with_revision(uuid,uuid,bigint,text,text,text),platform.installation_precondition(uuid,uuid,text,text),
            platform.installation_details(uuid,uuid,uuid,integer,text,text);
        DROP TRIGGER check_installation_binding ON integration.credential_bindings;
        DROP FUNCTION integration.check_installation_binding();
        DROP TABLE integration.installation_uninstalls;
        ALTER TABLE integration.discovery_work DROP COLUMN failure_reason,DROP COLUMN failure_correlation;
        """);
}
