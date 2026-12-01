using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201031000_PublisherRevocationReconciliation")]
public sealed class PublisherRevocationReconciliation : Migration
{
    private const string PriorActions = "'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','secret.binding.created','secret.binding.activated','secret.binding.pending','secret.binding.reconcile','secret.binding.revoked','secret.binding.recovered','secret.binding.quarantined','installation.approved','installation.staged'";

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}},'installation.publisher_revoked'));

        {{Reconciler(false)}}
        REVOKE ALL ON FUNCTION platform.reconcile_publisher_revocation(uuid) FROM PUBLIC;
        """);

    internal static string Reconciler(bool repair) => $$"""
        CREATE OR REPLACE FUNCTION platform.reconcile_publisher_revocation(t uuid) RETURNS text
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE target uuid; corr uuid; old_state text; evidence jsonb; recorded boolean;
        BEGIN
            IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid
                THEN RETURN 'REVOCATION_TENANT_INVALID'; END IF;
            SELECT x.id,a.correlation_id,jsonb_build_object('moduleId',w.module_id,'keyId',w.key_id,'revision',w.revision)
                INTO target,corr,evidence FROM integration.installations x
                JOIN integration.manifest_proofs p ON (p.tenant_id,p.installation_id)=(x.tenant_id,x.id) AND p.manifest_hash IN (x.candidate_hash,x.approved_hash)
                JOIN integration.publisher_anchors anchor ON (anchor.module_id,anchor.key_id,anchor.fingerprint)
                    =(p.module_id,p.key_id,p.key_fingerprint) AND anchor.revoked
                JOIN integration.publisher_revocation_work w ON (w.module_id,w.key_id)=(p.module_id,p.key_id)
                JOIN integration.publisher_anchor_audit a ON (a.module_id,a.key_id,a.revision)=(w.module_id,w.key_id,w.revision)
                WHERE x.tenant_id=t AND x.state<>'uninstalled' AND a.action='revoked'
                  AND (NOT EXISTS(SELECT FROM audit.entries done WHERE done.tenant_id=t AND done.target_id=x.id
                    AND done.action='installation.publisher_revoked' AND done.summary=jsonb_build_object('reasonToken','PUBLISHER_REVOKED','moduleId',w.module_id,'keyId',w.key_id,'revision',w.revision)::text)
                    {{(repair ? "OR integration.revocation_needs_repair(t,x.id)" : "")}})
                ORDER BY x.id LIMIT 1;
            IF NOT FOUND THEN RETURN 'REVOCATION_IDLE'; END IF;
            SELECT state INTO old_state FROM integration.installations WHERE tenant_id=t AND id=target FOR UPDATE;
            recorded:=EXISTS(SELECT FROM audit.entries done WHERE done.tenant_id=t AND done.target_id=target
                AND done.action='installation.publisher_revoked' AND done.summary=(evidence || '{"reasonToken":"PUBLISHER_REVOKED"}'::jsonb)::text);
            IF old_state='uninstalled' OR (recorded {{(repair ? "AND NOT integration.revocation_needs_repair(t,target)" : "")}})
                THEN RETURN 'REVOCATION_RETRY'; END IF;
            IF NOT EXISTS(SELECT FROM integration.installations x JOIN integration.manifest_proofs p
                ON (p.tenant_id,p.installation_id)=(x.tenant_id,x.id) AND p.manifest_hash IN (x.candidate_hash,x.approved_hash)
                JOIN integration.publisher_anchors anchor ON (anchor.module_id,anchor.key_id,anchor.fingerprint)
                    =(p.module_id,p.key_id,p.key_fingerprint) AND anchor.revoked
                JOIN integration.publisher_revocation_work w ON (w.module_id,w.key_id)=(p.module_id,p.key_id)
                JOIN integration.publisher_anchor_audit a ON (a.module_id,a.key_id,a.revision)=(w.module_id,w.key_id,w.revision)
                WHERE x.tenant_id=t AND x.id=target AND w.module_id=evidence->>'moduleId' AND w.key_id=evidence->>'keyId'
                  AND w.revision=(evidence->>'revision')::bigint AND a.action='revoked')
                THEN RETURN 'REVOCATION_RETRY'; END IF;
            UPDATE integration.installations SET state='disabled',revision=revision+1 WHERE tenant_id=t AND id=target AND state<>'disabled';
            UPDATE integration.installation_challenges SET status='invalidated' WHERE tenant_id=t AND installation_id=target AND status='pending';
            UPDATE integration.credential_bindings SET status='revoked',lease_id=NULL,lease_until=NULL
                WHERE tenant_id=t AND installation_id=target AND status<>'revoked';
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,'postgres',session_user,'installation.publisher_revoked',target,
                    evidence || jsonb_build_object('reasonToken',CASE WHEN recorded THEN 'PUBLISHER_REVOCATION_REPAIRED' ELSE 'PUBLISHER_REVOKED' END),corr::text);
            RETURN 'REVOCATION_APPLIED';
        END $f$;
        """;

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        DROP FUNCTION platform.reconcile_publisher_revocation(uuid);
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}}));
        """);
}
