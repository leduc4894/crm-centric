using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201028000_ProofKeyEligibility")]
public sealed class ProofKeyEligibility : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql(Definitions(false));

    internal static string Definitions(bool rotation, bool replace = false) => $$"""
        CREATE {{(rotation || replace ? "OR REPLACE " : "")}}FUNCTION platform.proof_key_flow(t uuid,i uuid,r uuid,iss text,sub text)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN 'PROOF_KEY_FLOW_DEFERRED'; END IF;
            IF NOT EXISTS(SELECT FROM integration.install_requests WHERE tenant_id=t AND installation_id=i)
                THEN RETURN 'LEGACY'; END IF;
            IF EXISTS(SELECT FROM integration.credential_bindings b
                JOIN integration.installations x ON (x.tenant_id,x.id)=(b.tenant_id,b.installation_id)
                JOIN integration.discovery_work w ON (w.tenant_id,w.installation_id)=(b.tenant_id,b.installation_id)
                WHERE b.tenant_id=t AND b.installation_id=i AND b.reference_id=r AND b.direction='inbound'
                    AND b.predecessor IS NULL AND b.revoked_at IS NULL AND b.status IN ('pending','reconcile','proof_ready')
                    AND ((x.state='discovered' AND w.status='pending')
                      OR (x.state IN ('validated','pending_approval') AND w.status='completed')))
                THEN RETURN 'PROOF_KEY_CONFIRMATION_REQUIRED'; END IF;
            {{(rotation ? """
            IF EXISTS(SELECT FROM integration.credential_bindings b JOIN integration.credential_bindings prior
                ON (prior.tenant_id,prior.installation_id,prior.reference_id)=(b.tenant_id,b.installation_id,b.predecessor)
                JOIN integration.installations x ON (x.tenant_id,x.id)=(b.tenant_id,b.installation_id)
                JOIN integration.installation_challenges j ON (j.tenant_id,j.installation_id,j.operation_id,j.credential_reference)
                    =(x.tenant_id,x.id,x.active_proof_operation,prior.reference_id)
                JOIN integration.publisher_anchors a ON (a.module_id,a.key_id,a.fingerprint,a.revision)
                    =(j.module_id,j.signing_key,j.fingerprint,j.anchor_revision)
                WHERE x.state IN ('active','degraded') AND j.status='consumed' AND NOT a.revoked AND j.origin=ANY(a.allowed_origins)
                    AND x.candidate_hash=j.manifest_hash AND x.approved_hash=j.manifest_hash AND x.granted_scopes=j.granted_scopes
                    AND b.tenant_id=t AND b.installation_id=i AND b.reference_id=r AND b.direction='inbound'
                    AND prior.direction='inbound' AND prior.status='active' AND prior.expires_at IS NULL AND prior.revoked_at IS NULL
                    AND b.status IN ('pending','reconcile','proof_ready') AND b.revoked_at IS NULL)
                THEN RETURN 'PROOF_KEY_CONFIRMATION_REQUIRED'; END IF;
            """ : "")}}
            RETURN 'PROOF_KEY_FLOW_DEFERRED';
        END $f$;
        REVOKE ALL ON FUNCTION platform.proof_key_flow(uuid,uuid,uuid,text,text) FROM PUBLIC;
        CREATE OR REPLACE FUNCTION platform.confirm_pending_proof_key(t uuid,i uuid,r uuid,op uuid,mac bytea,c uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE binding integration.credential_bindings; lifecycle text; discovery text;
        BEGIN
            IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid OR c IS NULL
                OR octet_length(mac) IS DISTINCT FROM 32 THEN RETURN false; END IF;
            {{(rotation ? """
            IF EXISTS(SELECT FROM integration.credential_bindings b WHERE b.tenant_id=t AND b.installation_id=i
                AND b.reference_id=r AND b.predecessor IS NOT NULL) THEN
                RETURN integration.confirm_rotation_key(t,i,r,op,mac,c);
            END IF;
            """ : "")}}
            SELECT x.state INTO lifecycle FROM integration.installations x WHERE x.tenant_id=t AND x.id=i FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            SELECT w.status INTO discovery FROM integration.discovery_work w WHERE w.tenant_id=t AND w.installation_id=i;
            IF NOT FOUND OR NOT ((lifecycle='discovered' AND discovery='pending') OR
                (lifecycle IN ('validated','pending_approval') AND discovery='completed')) THEN RETURN false; END IF;
            SELECT * INTO binding FROM integration.credential_bindings b WHERE b.tenant_id=t AND b.installation_id=i
                AND b.reference_id=r AND b.operation_id=op AND b.payload_mac=mac AND b.direction='inbound'
                AND b.revoked_at IS NULL AND b.predecessor IS NULL FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            IF binding.status='proof_ready' THEN RETURN true; END IF;
            IF binding.status NOT IN ('pending','reconcile') THEN RETURN false; END IF;
            UPDATE integration.credential_bindings SET status='proof_ready',lease_id=NULL,lease_until=NULL,
                proof_confirmed_at=clock_timestamp(),proof_confirmed_by=session_user,proof_confirmation_id=c,proof_storage_version=1
                WHERE tenant_id=t AND reference_id=r;
            RETURN true;
        END $f$;
        """;

    // Keep the corrected confirmation fence on rollback, including for already-issued receipts.
    protected override void Down(MigrationBuilder migrations) =>
        migrations.Sql("DROP FUNCTION platform.proof_key_flow(uuid,uuid,uuid,text,text)");
}
