using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Ungranted read model only. The caller must reverify proof and obtain a
// destination-bound egress permit; this function never authorizes a fetch.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128240000_InstallationSchemaCandidate")]
public sealed class InstallationSchemaCandidate : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.get_installation_schema_candidate(p_tenant uuid,p_work uuid,p_token bigint)
        RETURNS TABLE(manifest_url text,manifest_bytes bytea,sidecar_url text,sidecar_bytes bytea,manifest_hash text,schema_origins text[],trust_revision bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_installation uuid; v_issuer text; v_subject text; v_head bigint;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'schema candidate requires read committed'; END IF;
          IF p_tenant IS NULL OR p_work IS NULL OR p_token IS NULL THEN RETURN; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT i.id,coalesce(c.actor_issuer,i.actor_issuer),coalesce(c.actor_subject,i.actor_subject)
            INTO v_installation,v_issuer,v_subject
            FROM platform.installations i JOIN platform.installation_work w ON w.tenant_id=i.tenant_id AND w.installation_id=i.id
            JOIN platform.installation_manifest_snapshots s ON s.tenant_id=i.tenant_id AND s.installation_id=i.id
            LEFT JOIN platform.installation_egress_consents c ON c.tenant_id=i.tenant_id AND c.installation_id=i.id
              AND c.consent_revision=i.revision-1 AND c.manifest_hash=s.manifest_hash
              AND cardinality(c.approved_origins)=cardinality(s.schema_origins)
              AND c.approved_origins @> s.schema_origins AND c.approved_origins <@ s.schema_origins
            WHERE w.tenant_id=p_tenant AND w.id=p_work AND i.phase='fetching_schemas'
              AND s.sidecar_bytes IS NOT NULL AND (cardinality(s.schema_origins)=0 OR c.installation_id IS NOT NULL);
          IF NOT FOUND OR NOT platform.lock_installation_consent_actors(p_tenant,v_installation,v_issuer,v_subject) THEN RETURN; END IF;
          SELECT h.revision INTO v_head FROM platform.installation_trust_head h WHERE h.singleton AND h.snapshot IS NOT NULL FOR SHARE;
          IF NOT FOUND THEN RETURN; END IF;
          PERFORM i.id FROM platform.installations i WHERE i.tenant_id=p_tenant AND i.id=v_installation AND i.phase='fetching_schemas' FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.id=p_work AND w.installation_id=v_installation
            AND w.state='leased' AND w.claim_token=p_token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY SELECT i.manifest_url,s.manifest_bytes,s.sidecar_url,s.sidecar_bytes,s.manifest_hash,s.schema_origins,v_head
            FROM platform.installations i JOIN platform.installation_manifest_snapshots s ON s.tenant_id=i.tenant_id AND s.installation_id=i.id
            WHERE i.tenant_id=p_tenant AND i.id=v_installation AND i.phase='fetching_schemas' AND s.sidecar_bytes IS NOT NULL
              AND (cardinality(s.schema_origins)=0 OR EXISTS(SELECT FROM platform.installation_egress_consents c
                WHERE c.tenant_id=i.tenant_id AND c.installation_id=i.id AND c.consent_revision=i.revision-1 AND c.manifest_hash=s.manifest_hash
                  AND c.actor_issuer=v_issuer AND c.actor_subject=v_subject AND cardinality(c.approved_origins)=cardinality(s.schema_origins)
                  AND c.approved_origins @> s.schema_origins AND c.approved_origins <@ s.schema_origins));
        END $f$;
        REVOKE ALL ON FUNCTION platform.get_installation_schema_candidate(uuid,uuid,bigint) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP FUNCTION platform.get_installation_schema_candidate(uuid,uuid,bigint);");
}
