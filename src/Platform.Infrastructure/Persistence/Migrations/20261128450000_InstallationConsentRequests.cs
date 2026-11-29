using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Intent storage only: an isolated worker must reverify the signed snapshot and
// current authority before any consent takes effect. No endpoint is wired here.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128450000_InstallationConsentRequests")]
public sealed class InstallationConsentRequests : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.installation_consent_requests (
          tenant_id uuid NOT NULL, id uuid NOT NULL, installation_id uuid NOT NULL, revision bigint NOT NULL CHECK(revision>0),
          manifest_hash text NOT NULL CHECK(manifest_hash ~ '^[a-f0-9]{64}$'), origins text[] NOT NULL,
          actor_issuer text NOT NULL, actor_subject text NOT NULL, correlation_id uuid NOT NULL,
          state text NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','leased','completed','failed')),
          claim_token bigint NOT NULL DEFAULT 0 CHECK(claim_token>=0), lease_until timestamptz,
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY(tenant_id,id), UNIQUE(tenant_id,installation_id,revision),
          FOREIGN KEY(tenant_id,installation_id) REFERENCES platform.installations(tenant_id,id) ON DELETE RESTRICT,
          CHECK((state='leased')=(lease_until IS NOT NULL))
        );
        ALTER TABLE platform.installation_consent_requests ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_consent_requests FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_consent_requests_tenant ON platform.installation_consent_requests
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_consent_requests FROM PUBLIC;

        CREATE FUNCTION platform.request_installation_consent(p_installation uuid,p_issuer text,p_subject text,
          p_revision bigint,p_hash text,p_origins text[],p_correlation uuid)
        RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_tenant uuid; v_id uuid; v_hash text; v_origins text[]; v_sorted text[]; v_revision bigint; v_phase text;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'consent request requires read committed'; END IF;
          BEGIN v_tenant:=NULLIF(current_setting('crm.tenant_id',true),'')::uuid;
          EXCEPTION WHEN invalid_text_representation THEN RETURN NULL; END;
          IF v_tenant IS NULL OR p_installation IS NULL OR p_issuer IS NULL OR p_subject IS NULL OR p_revision IS NULL OR p_revision<=0
            OR p_hash IS NULL OR p_hash !~ '^[a-f0-9]{64}$' OR p_origins IS NULL OR cardinality(p_origins)>1024
            OR array_position(p_origins,NULL) IS NOT NULL OR p_correlation IS NULL OR p_correlation='00000000-0000-0000-0000-000000000000'::uuid
            OR (SELECT count(DISTINCT x) FROM unnest(p_origins) x)<>cardinality(p_origins)
            OR EXISTS(SELECT FROM unnest(p_origins) x WHERE NOT platform.is_canonical_installation_origin(x)) THEN RETURN NULL; END IF;
          IF NOT platform.lock_installation_consent_actors(v_tenant,p_installation,p_issuer,p_subject) THEN RETURN NULL; END IF;
          SELECT i.phase,i.revision,s.manifest_hash,s.schema_origins INTO v_phase,v_revision,v_hash,v_origins
            FROM platform.installations i JOIN platform.installation_manifest_snapshots s ON s.tenant_id=i.tenant_id AND s.installation_id=i.id
            WHERE i.tenant_id=v_tenant AND i.id=p_installation FOR UPDATE OF i;
          IF NOT FOUND OR v_phase<>'awaiting_egress_consent' OR v_revision<>p_revision OR v_hash<>p_hash
            OR cardinality(v_origins)=0 OR cardinality(v_origins)<>cardinality(p_origins)
            OR NOT (v_origins @> p_origins AND v_origins <@ p_origins) THEN RETURN NULL; END IF;
          SELECT coalesce(array_agg(x ORDER BY x COLLATE "C"),ARRAY[]::text[]) INTO v_sorted FROM unnest(p_origins) x;
          INSERT INTO platform.installation_consent_requests(tenant_id,id,installation_id,revision,manifest_hash,origins,actor_issuer,actor_subject,correlation_id)
            VALUES(v_tenant,gen_random_uuid(),p_installation,p_revision,p_hash,v_sorted,p_issuer,p_subject,p_correlation)
            ON CONFLICT(tenant_id,installation_id,revision) DO NOTHING;
          SELECT r.id INTO v_id FROM platform.installation_consent_requests r
            WHERE r.tenant_id=v_tenant AND r.installation_id=p_installation AND r.revision=p_revision
              AND r.manifest_hash=p_hash AND r.origins=v_sorted AND r.actor_issuer=p_issuer AND r.actor_subject=p_subject;
          RETURN v_id;
        END $f$;
        REVOKE ALL ON FUNCTION platform.request_installation_consent(uuid,text,text,bigint,text,text[],uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installation_consent_requests IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_consent_requests) THEN RAISE EXCEPTION 'consent requests exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.request_installation_consent(uuid,text,text,bigint,text,text[],uuid);
        DROP TABLE platform.installation_consent_requests;
        """);
}
