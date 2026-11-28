using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// No role is granted these functions by default. Current signature and snapshot
// projection must be reverified by the trusted adapter under the same trust lock.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128130000_InstallationConsentReverification")]
public sealed class InstallationConsentReverification : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.lock_installation_consent_actors(p_tenant uuid,p_installation uuid,p_issuer text,p_subject text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_creator_issuer text; v_creator_subject text; actor record;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'consent actor lock requires read committed'; END IF;
          IF p_tenant IS NULL OR p_installation IS NULL OR p_issuer IS NULL OR p_subject IS NULL THEN RETURN false; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT i.actor_issuer,i.actor_subject INTO v_creator_issuer,v_creator_subject FROM platform.installations i
            WHERE i.tenant_id=p_tenant AND i.id=p_installation;
          IF NOT FOUND THEN RETURN false; END IF;
          FOR actor IN SELECT * FROM (SELECT v_creator_issuer AS issuer,v_creator_subject AS subject UNION SELECT p_issuer,p_subject) a ORDER BY a.issuer COLLATE "C",a.subject COLLATE "C" LOOP
            IF NOT platform.lock_active_membership(actor.issuer,actor.subject,p_tenant) THEN RETURN false; END IF;
          END LOOP;
          FOR actor IN SELECT * FROM (SELECT v_creator_issuer AS issuer,v_creator_subject AS subject UNION SELECT p_issuer,p_subject) a ORDER BY a.issuer COLLATE "C",a.subject COLLATE "C" LOOP
            IF NOT platform.lock_verified_staff(actor.issuer,actor.subject) OR NOT EXISTS(SELECT FROM platform.memberships m WHERE m.tenant_id=p_tenant
              AND m.issuer=actor.issuer AND m.subject=actor.subject AND m.status='active' AND m.role IN ('owner','admin')) THEN RETURN false; END IF;
          END LOOP;
          RETURN true;
        END $f$;
        CREATE FUNCTION platform.lock_installation_consent_proof(p_tenant uuid,p_installation uuid)
        RETURNS TABLE(manifest_url text,manifest_bytes bytea,sidecar_url text,sidecar_bytes bytea,manifest_hash text,module_id text,version text,requested_scopes text[],requested_origins text[],schema_origins text[],publisher_key_id text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'consent proof requires read committed'; END IF;
          IF p_tenant IS NULL OR p_installation IS NULL THEN RETURN; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          RETURN QUERY SELECT i.manifest_url,s.manifest_bytes,s.sidecar_url,s.sidecar_bytes,s.manifest_hash,s.module_id,s.version,s.requested_scopes,s.requested_origins,s.schema_origins,s.publisher_key_id
            FROM platform.installations i JOIN platform.installation_manifest_snapshots s ON s.tenant_id=i.tenant_id AND s.installation_id=i.id
            WHERE i.tenant_id=p_tenant AND i.id=p_installation AND s.sidecar_bytes IS NOT NULL FOR UPDATE OF i;
        END $f$;
        CREATE FUNCTION platform.store_reverified_installation_consent(p_tenant uuid,p_installation uuid,p_issuer text,p_subject text,
          p_revision bigint,p_hash text,p_origins text[],p_correlation uuid,p_current_revision bigint)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_phase text; v_revision bigint; v_hash text; v_origins text[]; v_snapshot_trust bigint; v_head bigint;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'consent requires read committed isolation'; END IF;
          IF p_tenant IS NULL OR p_installation IS NULL OR p_issuer IS NULL OR p_subject IS NULL OR p_revision IS NULL OR p_hash IS NULL
            OR p_origins IS NULL OR p_correlation IS NULL OR p_current_revision IS NULL OR cardinality(p_origins)>1024 OR array_position(p_origins,NULL) IS NOT NULL THEN RETURN 'conflict'; END IF;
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
          IF p_current_revision<>v_head THEN RETURN 'trust_changed'; END IF;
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
        REVOKE ALL ON FUNCTION platform.lock_installation_consent_actors(uuid,uuid,text,text),platform.lock_installation_consent_proof(uuid,uuid),platform.store_reverified_installation_consent(uuid,uuid,text,text,bigint,text,text[],uuid,bigint) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION platform.store_reverified_installation_consent(uuid,uuid,text,text,bigint,text,text[],uuid,bigint);
        DROP FUNCTION platform.lock_installation_consent_proof(uuid,uuid);
        DROP FUNCTION platform.lock_installation_consent_actors(uuid,uuid,text,text);
        """);
}
