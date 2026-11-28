using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// No production grants. The caller must verify the signed snapshot against
// current locked trust in this same transaction before invoking this boundary.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128120000_InstallationEgressConsent")]
public sealed class InstallationEgressConsent : Migration
{
    private const string Actions = "'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','installation.accepted'";
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK (action IN ({{Actions}},'installation.egress_consent'));
        CREATE TABLE platform.installation_egress_consents (
          tenant_id uuid NOT NULL,installation_id uuid NOT NULL,manifest_hash text NOT NULL,
          consent_revision bigint NOT NULL,approved_origins text[] NOT NULL,actor_issuer text NOT NULL,actor_subject text NOT NULL,correlation_id uuid NOT NULL,
          PRIMARY KEY(tenant_id,installation_id,consent_revision),
          FOREIGN KEY(tenant_id,installation_id) REFERENCES platform.installations(tenant_id,id) ON DELETE RESTRICT
        );
        ALTER TABLE platform.installation_egress_consents ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_egress_consents FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_egress_consents_tenant ON platform.installation_egress_consents
          USING (tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_egress_consents FROM PUBLIC;
        CREATE FUNCTION platform.store_installation_egress_consent(p_tenant uuid,p_installation uuid,p_issuer text,p_subject text,
          p_revision bigint,p_hash text,p_origins text[],p_correlation uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_phase text; v_revision bigint; v_hash text; v_origins text[]; v_snapshot_trust bigint; v_head bigint;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'consent requires read committed isolation'; END IF;
          IF p_tenant IS NULL OR p_installation IS NULL OR p_issuer IS NULL OR p_subject IS NULL OR p_revision IS NULL OR p_hash IS NULL
            OR p_origins IS NULL OR p_correlation IS NULL OR cardinality(p_origins)>1024 OR array_position(p_origins,NULL) IS NOT NULL THEN RETURN 'conflict'; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          IF NOT platform.lock_active_membership(p_issuer,p_subject,p_tenant) OR NOT platform.lock_verified_staff(p_issuer,p_subject)
            OR NOT EXISTS(SELECT FROM platform.memberships m WHERE m.tenant_id=p_tenant AND m.issuer=p_issuer AND m.subject=p_subject AND m.status='active' AND m.role IN ('owner','admin')) THEN RETURN 'forbidden'; END IF;
          SELECT h.revision INTO v_head FROM platform.installation_trust_head h WHERE h.singleton AND h.snapshot IS NOT NULL FOR SHARE;
          IF NOT FOUND THEN RETURN 'trust_changed'; END IF;
          SELECT i.phase,i.revision,s.manifest_hash,s.schema_origins,s.trust_revision INTO v_phase,v_revision,v_hash,v_origins,v_snapshot_trust
            FROM platform.installations i LEFT JOIN platform.installation_manifest_snapshots s ON s.tenant_id=i.tenant_id AND s.installation_id=i.id AND s.sidecar_bytes IS NOT NULL
            WHERE i.tenant_id=p_tenant AND i.id=p_installation FOR UPDATE OF i;
          IF NOT FOUND THEN RETURN 'not_found'; END IF;
          IF v_revision<>p_revision THEN RETURN 'stale'; END IF;
          IF v_phase<>'awaiting_egress_consent' OR v_hash IS NULL OR v_hash<>p_hash OR cardinality(v_origins)=0
            OR cardinality(p_origins)<>cardinality(v_origins) OR NOT (p_origins @> v_origins AND p_origins <@ v_origins)
            OR (SELECT count(DISTINCT o) FROM unnest(p_origins) o)<>cardinality(p_origins) THEN RETURN 'conflict'; END IF;
          IF v_snapshot_trust<>v_head THEN RETURN 'trust_changed'; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.installation_id=p_installation AND w.state='pending' FOR UPDATE;
          IF NOT FOUND THEN RETURN 'conflict'; END IF;
          INSERT INTO platform.installation_egress_consents(tenant_id,installation_id,manifest_hash,consent_revision,approved_origins,actor_issuer,actor_subject,correlation_id)
            VALUES(p_tenant,p_installation,v_hash,v_revision,p_origins,p_issuer,p_subject,p_correlation);
          UPDATE platform.installations SET phase='fetching_schemas',revision=revision+1 WHERE tenant_id=p_tenant AND id=p_installation;
          UPDATE platform.installation_work SET next_attempt_at=clock_timestamp() WHERE tenant_id=p_tenant AND installation_id=p_installation;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),p_tenant,p_issuer,p_subject,'installation.egress_consent',p_installation,'Schema egress consent recorded',p_correlation::text);
          RETURN 'accepted';
        END $f$;
        REVOKE ALL ON FUNCTION platform.store_installation_egress_consent(uuid,uuid,text,text,bigint,text,text[],uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'consent downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_work,platform.installation_egress_consents,audit.entries IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_egress_consents) OR EXISTS(SELECT FROM audit.entries WHERE action='installation.egress_consent') THEN
              RAISE EXCEPTION 'installation consent exists; use a forward fix';
            END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.store_installation_egress_consent(uuid,uuid,text,text,bigint,text,text[],uuid);
        DROP TABLE platform.installation_egress_consents;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK (action IN ({{Actions}}));
        """);
}
