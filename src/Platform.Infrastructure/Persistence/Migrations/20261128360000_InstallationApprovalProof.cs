using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Ungranted proof reader. A trusted caller must reverify signature and schema
// graph under these locks; this function does not grant approval or activation.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128360000_InstallationApprovalProof")]
public sealed class InstallationApprovalProof : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.lock_installation_approval_proof(p_tenant uuid,p_installation uuid,p_issuer text,p_subject text)
        RETURNS TABLE(manifest_url text,manifest_bytes bytea,sidecar_url text,sidecar_bytes bytea,manifest_hash text,module_id text,version text,
          requested_scopes text[],requested_origins text[],schema_origins text[],trust_revision bigint,allowed_origins text[],schema_uris text[],schema_versions text[],schema_hashes text[],schema_bytes bytea[])
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_creator_issuer text; v_creator_subject text; v_consent_issuer text; v_consent_subject text; v_trust bigint; v_allowed text[]; actor record;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'approval proof requires read committed'; END IF;
          IF p_tenant IS NULL OR p_installation IS NULL OR p_issuer IS NULL OR p_subject IS NULL THEN RETURN; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT i.actor_issuer,i.actor_subject,coalesce(c.actor_issuer,i.actor_issuer),coalesce(c.actor_subject,i.actor_subject)
            INTO v_creator_issuer,v_creator_subject,v_consent_issuer,v_consent_subject
            FROM platform.installations i JOIN platform.installation_manifest_snapshots s ON s.tenant_id=i.tenant_id AND s.installation_id=i.id
            LEFT JOIN platform.installation_egress_consents c ON c.tenant_id=i.tenant_id AND c.installation_id=i.id AND c.consent_revision=i.active_consent_revision
              AND c.manifest_hash=s.manifest_hash AND cardinality(c.approved_origins)=cardinality(s.schema_origins)
              AND c.approved_origins @> s.schema_origins AND c.approved_origins <@ s.schema_origins
            WHERE i.tenant_id=p_tenant AND i.id=p_installation AND i.phase='pending_approval' AND s.schemas_verified AND s.sidecar_bytes IS NOT NULL
              AND (cardinality(s.schema_origins)=0 OR c.installation_id IS NOT NULL);
          IF NOT FOUND THEN RETURN; END IF;
          FOR actor IN SELECT * FROM (SELECT v_creator_issuer AS issuer,v_creator_subject AS subject UNION SELECT v_consent_issuer,v_consent_subject UNION SELECT p_issuer,p_subject) a ORDER BY a.issuer COLLATE "C",a.subject COLLATE "C" LOOP
            IF NOT platform.lock_active_membership(actor.issuer,actor.subject,p_tenant) THEN RETURN; END IF;
          END LOOP;
          FOR actor IN SELECT * FROM (SELECT v_creator_issuer AS issuer,v_creator_subject AS subject UNION SELECT v_consent_issuer,v_consent_subject UNION SELECT p_issuer,p_subject) a ORDER BY a.issuer COLLATE "C",a.subject COLLATE "C" LOOP
            IF NOT platform.lock_verified_staff(actor.issuer,actor.subject) OR NOT EXISTS(SELECT FROM platform.memberships m WHERE m.tenant_id=p_tenant
              AND m.issuer=actor.issuer AND m.subject=actor.subject AND m.status='active' AND m.role IN ('owner','admin')) THEN RETURN; END IF;
          END LOOP;
          SELECT h.revision INTO v_trust FROM platform.installation_trust_head h WHERE h.singleton AND h.snapshot IS NOT NULL FOR SHARE;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT h.allowed_origins INTO v_allowed FROM platform.installation_egress_policy_head h WHERE h.singleton AND h.allowed_origins IS NOT NULL FOR SHARE;
          IF NOT FOUND THEN RETURN; END IF;
          PERFORM i.id FROM platform.installations i WHERE i.tenant_id=p_tenant AND i.id=p_installation AND i.phase='pending_approval'
            AND i.actor_issuer=v_creator_issuer AND i.actor_subject=v_creator_subject FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY SELECT i.manifest_url,s.manifest_bytes,s.sidecar_url,s.sidecar_bytes,s.manifest_hash,s.module_id,s.version,
            s.requested_scopes,s.requested_origins,s.schema_origins,v_trust,v_allowed,
            coalesce((SELECT array_agg(x.uri ORDER BY x.ordinal) FROM platform.installation_schema_snapshots x WHERE x.tenant_id=p_tenant AND x.installation_id=p_installation),ARRAY[]::text[]),
            coalesce((SELECT array_agg(x.version ORDER BY x.ordinal) FROM platform.installation_schema_snapshots x WHERE x.tenant_id=p_tenant AND x.installation_id=p_installation),ARRAY[]::text[]),
            coalesce((SELECT array_agg(x.sha256 ORDER BY x.ordinal) FROM platform.installation_schema_snapshots x WHERE x.tenant_id=p_tenant AND x.installation_id=p_installation),ARRAY[]::text[]),
            coalesce((SELECT array_agg(x.bytes ORDER BY x.ordinal) FROM platform.installation_schema_snapshots x WHERE x.tenant_id=p_tenant AND x.installation_id=p_installation),ARRAY[]::bytea[])
            FROM platform.installations i JOIN platform.installation_manifest_snapshots s ON s.tenant_id=i.tenant_id AND s.installation_id=i.id
            WHERE i.tenant_id=p_tenant AND i.id=p_installation AND i.phase='pending_approval' AND s.schemas_verified AND s.sidecar_bytes IS NOT NULL
              AND (cardinality(s.schema_origins)=0 OR EXISTS(SELECT FROM platform.installation_egress_consents c WHERE c.tenant_id=i.tenant_id AND c.installation_id=i.id
                AND c.consent_revision=i.active_consent_revision AND c.manifest_hash=s.manifest_hash AND c.actor_issuer=v_consent_issuer AND c.actor_subject=v_consent_subject
                AND cardinality(c.approved_origins)=cardinality(s.schema_origins) AND c.approved_origins @> s.schema_origins AND c.approved_origins <@ s.schema_origins));
        END $f$;
        REVOKE ALL ON FUNCTION platform.lock_installation_approval_proof(uuid,uuid,text,text) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'approval proof downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations) THEN RAISE EXCEPTION 'installation data exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.lock_installation_approval_proof(uuid,uuid,text,text);
        """);
}
