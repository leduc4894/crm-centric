using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201041000_InstallationReapproval")]
public sealed class InstallationReapproval : Migration
{
    private const string PreviousActions = InitialChallengeDelivery.PriorActions +
        ",'installation.activated','installation.challenge_restarted','installation.disabled','installation.rotation_requested'";

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PreviousActions}},'installation.reapproval_requested'));

        {{RequestFunction("")}}
        CREATE FUNCTION platform.reapproval_evidence(t uuid,i uuid,v bigint,iss text,sub text)
        RETURNS TABLE(manifest bytea,sidecar bytea,source text,origin text,module text,signing_key text,public_key bytea,
            fingerprint bytea,anchor_revision bigint)
        LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT e.* FROM platform.approval_evidence(t,i,v,iss,sub) e
            WHERE EXISTS(SELECT FROM audit.entries WHERE tenant_id=t AND target_id=i AND action='installation.reapproval_requested'
                AND summary=jsonb_build_object('revision',v)::text)
        $f$;
        REVOKE ALL ON FUNCTION platform.reapproval_evidence(uuid,uuid,bigint,text,text) FROM PUBLIC;
        REVOKE ALL ON FUNCTION platform.request_installation_reapproval(uuid,uuid,bigint,text,text,text) FROM PUBLIC;
        """);

    internal static string RequestFunction(string authorityCheck) => $$"""
        CREATE OR REPLACE FUNCTION platform.request_installation_reapproval(t uuid,i uuid,v bigint,iss text,sub text,c text)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE current_row integration.installations; verified_hash bytea;
        BEGIN
            {{authorityCheck}}
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN 'NOT_FOUND'; END IF;
            SELECT s.manifest_hash INTO verified_hash FROM integration.installations x
                JOIN integration.manifest_snapshots s ON (s.tenant_id,s.installation_id,s.manifest_hash)=(t,i,x.candidate_hash)
                JOIN integration.manifest_proofs p ON (p.tenant_id,p.installation_id,p.manifest_hash)=(t,i,s.manifest_hash)
                JOIN integration.install_requests r ON (r.tenant_id,r.installation_id)=(t,i)
                JOIN integration.discovery_work w ON (w.tenant_id,w.installation_id)=(t,i)
                JOIN integration.publisher_anchors a ON (a.module_id,a.key_id,a.fingerprint,a.revision)
                    =(p.module_id,p.key_id,p.key_fingerprint,w.anchor_revision)
                WHERE x.tenant_id=t AND x.id=i AND sha256(s.manifest)=s.manifest_hash
                    AND w.status='completed' AND NOT a.revoked AND w.verified_origin=ANY(a.allowed_origins)
                    AND (p.manifest_source,p.actor_issuer,p.actor_subject)=(r.manifest_url,r.actor_issuer,r.actor_subject)
                FOR UPDATE OF a;
            SELECT * INTO current_row FROM integration.installations WHERE tenant_id=t AND id=i FOR UPDATE;
            IF NOT FOUND THEN RETURN 'NOT_FOUND'; END IF;
            IF current_row.revision IS DISTINCT FROM v THEN RETURN 'VERSION_CONFLICT'; END IF;
            IF current_row.state NOT IN ('pending_approval','disabled') THEN RETURN 'INSTALLATION_STATE_INVALID'; END IF;
            IF verified_hash IS NULL OR verified_hash IS DISTINCT FROM current_row.candidate_hash THEN RETURN 'PUBLISHER_TRUST_UNAVAILABLE'; END IF;
            IF current_row.state='pending_approval' THEN
                IF current_row.approved_hash IS NULL AND EXISTS(SELECT FROM audit.entries WHERE tenant_id=t AND target_id=i
                    AND action='installation.reapproval_requested' AND summary=jsonb_build_object('revision',v)::text) THEN RETURN 'PENDING_APPROVAL'; END IF;
                RETURN 'INSTALLATION_STATE_INVALID';
            END IF;
            IF EXISTS(SELECT FROM integration.credential_bindings WHERE tenant_id=t AND installation_id=i AND status<>'revoked')
                THEN RETURN 'INSTALLATION_STATE_INVALID'; END IF;
            UPDATE integration.installations SET state='pending_approval',revision=v+1,approved_hash=NULL,
                granted_scopes='{}',active_proof_operation=NULL WHERE tenant_id=t AND id=i;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,iss,sub,'installation.reapproval_requested',i,jsonb_build_object('revision',v+1),c);
            RETURN 'PENDING_APPROVAL';
        END $f$;
        """;

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PreviousActions}}));
        DROP FUNCTION platform.reapproval_evidence(uuid,uuid,bigint,text,text);
        DROP FUNCTION platform.request_installation_reapproval(uuid,uuid,bigint,text,text,text);
        """);
}
