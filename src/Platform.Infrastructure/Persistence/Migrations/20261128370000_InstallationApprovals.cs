using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Ungranted SQL storage boundary; a trusted managed caller must reverify the
// signed manifest and complete schema graph under the same transaction locks.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128370000_InstallationApprovals")]
public sealed class InstallationApprovals : Migration
{
    private const string Actions="'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','installation.accepted','installation.egress_consent'";
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}},'installation.approved'));
        ALTER TABLE platform.installations DROP CONSTRAINT installations_phase_check;
        ALTER TABLE platform.installations ADD CONSTRAINT installations_phase_check CHECK(phase IN ('pending_manifest','awaiting_egress_consent','fetching_schemas','pending_approval','activating','failed','uninstalled'));
        CREATE TABLE platform.installation_approvals (
          tenant_id uuid NOT NULL,installation_id uuid NOT NULL,approval_revision bigint NOT NULL,manifest_hash text NOT NULL,
          schema_hashes text[] NOT NULL,granted_scopes text[] NOT NULL,approved_origins text[] NOT NULL,trust_revision bigint NOT NULL,
          actor_issuer text NOT NULL,actor_subject text NOT NULL,correlation_id uuid NOT NULL,approved_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY(tenant_id,installation_id,approval_revision),
          FOREIGN KEY(tenant_id,installation_id) REFERENCES platform.installation_manifest_snapshots(tenant_id,installation_id) ON DELETE RESTRICT
        );
        ALTER TABLE platform.installation_approvals ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_approvals FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_approvals_tenant ON platform.installation_approvals
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_approvals FROM PUBLIC;
        CREATE FUNCTION platform.store_installation_approval(p_tenant uuid,p_installation uuid,p_issuer text,p_subject text,p_revision bigint,p_hash text,
          p_schema_hashes text[],p_scopes text[],p_origins text[],p_correlation uuid,p_trust bigint)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_revision bigint; v_hash text; v_trust bigint; v_requested_scopes text[]; v_requested_origins text[]; v_schema_origins text[]; v_allowed text[]; v_hashes text[];
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'approval requires read committed'; END IF;
          IF p_tenant IS NULL OR p_installation IS NULL OR p_issuer IS NULL OR p_subject IS NULL OR p_revision IS NULL OR p_hash IS NULL OR p_schema_hashes IS NULL OR p_scopes IS NULL OR p_origins IS NULL OR p_correlation IS NULL OR p_trust IS NULL
            OR cardinality(p_schema_hashes)>1024 OR cardinality(p_scopes)>1024 OR cardinality(p_origins)>1024 OR array_position(p_schema_hashes,NULL) IS NOT NULL OR array_position(p_scopes,NULL) IS NOT NULL OR array_position(p_origins,NULL) IS NOT NULL
            OR (SELECT count(DISTINCT x) FROM unnest(p_schema_hashes) x)<>cardinality(p_schema_hashes) OR (SELECT count(DISTINCT x) FROM unnest(p_scopes) x)<>cardinality(p_scopes) OR (SELECT count(DISTINCT x) FROM unnest(p_origins) x)<>cardinality(p_origins) THEN RETURN 'conflict'; END IF;
          SELECT p.manifest_hash,p.trust_revision,p.requested_scopes,p.requested_origins,p.schema_origins,p.allowed_origins
            INTO v_hash,v_trust,v_requested_scopes,v_requested_origins,v_schema_origins,v_allowed
            FROM platform.lock_installation_approval_proof(p_tenant,p_installation,p_issuer,p_subject) p;
          IF NOT FOUND THEN RETURN 'not_found'; END IF;
          SELECT i.revision INTO v_revision FROM platform.installations i WHERE i.tenant_id=p_tenant AND i.id=p_installation AND i.phase='pending_approval';
          IF NOT FOUND THEN RETURN 'not_found'; END IF;
          IF v_revision<>p_revision THEN RETURN 'stale'; END IF;
          SELECT coalesce(array_agg(DISTINCT s.sha256),ARRAY[]::text[]) INTO v_hashes FROM platform.installation_schema_snapshots s WHERE s.tenant_id=p_tenant AND s.installation_id=p_installation;
          IF v_hash<>p_hash OR v_trust<>p_trust OR NOT (p_schema_hashes @> v_hashes AND p_schema_hashes <@ v_hashes)
            OR NOT (p_scopes <@ v_requested_scopes) OR NOT (p_origins <@ v_requested_origins) OR NOT (p_origins <@ v_allowed) OR NOT (v_schema_origins <@ p_origins) THEN RETURN 'conflict'; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.installation_id=p_installation AND w.state='completed' FOR UPDATE;
          IF NOT FOUND THEN RETURN 'conflict'; END IF;
          INSERT INTO platform.installation_approvals(tenant_id,installation_id,approval_revision,manifest_hash,schema_hashes,granted_scopes,approved_origins,trust_revision,actor_issuer,actor_subject,correlation_id)
            VALUES(p_tenant,p_installation,p_revision,p_hash,p_schema_hashes,p_scopes,p_origins,p_trust,p_issuer,p_subject,p_correlation);
          UPDATE platform.installations SET phase='activating',revision=revision+1 WHERE tenant_id=p_tenant AND id=p_installation;
          UPDATE platform.installation_work SET state='pending',attempt=0,next_attempt_at=clock_timestamp() WHERE tenant_id=p_tenant AND installation_id=p_installation;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),p_tenant,p_issuer,p_subject,'installation.approved',p_installation,'Installation approval recorded',p_correlation::text);
          RETURN 'accepted';
        END $f$;
        REVOKE ALL ON FUNCTION platform.store_installation_approval(uuid,uuid,text,text,bigint,text,text[],text[],text[],uuid,bigint) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'approval downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installations,platform.installation_approvals,audit.entries IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installations) OR EXISTS(SELECT FROM platform.installation_approvals) OR EXISTS(SELECT FROM audit.entries WHERE action='installation.approved') THEN RAISE EXCEPTION 'installation approval data exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.store_installation_approval(uuid,uuid,text,text,bigint,text,text[],text[],text[],uuid,bigint);
        DROP TABLE platform.installation_approvals;
        ALTER TABLE platform.installations DROP CONSTRAINT installations_phase_check;
        ALTER TABLE platform.installations ADD CONSTRAINT installations_phase_check CHECK(phase IN ('pending_manifest','awaiting_egress_consent','fetching_schemas','pending_approval','failed','uninstalled'));
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{Actions}}));
        """);
}
