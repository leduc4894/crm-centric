using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128470000_InstallationApprovalRequests")]
public sealed class InstallationApprovalRequests : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.installation_approval_requests (
          tenant_id uuid NOT NULL,id uuid NOT NULL,installation_id uuid NOT NULL,revision bigint NOT NULL CHECK(revision>0),
          manifest_hash text NOT NULL CHECK(manifest_hash ~ '^[a-f0-9]{64}$'),schema_hashes text[] NOT NULL,scopes text[] NOT NULL,origins text[] NOT NULL,
          actor_issuer text NOT NULL,actor_subject text NOT NULL,correlation_id uuid NOT NULL,
          state text NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','completed','failed')),result text,
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(),PRIMARY KEY(tenant_id,id),UNIQUE(tenant_id,installation_id,revision),
          FOREIGN KEY(tenant_id,installation_id) REFERENCES platform.installations(tenant_id,id) ON DELETE RESTRICT,
          CHECK((state='pending' AND result IS NULL) OR (state='completed' AND result='accepted') OR
            (state='failed' AND result IN ('forbidden','not_found','stale','conflict','trust_changed')))
        );
        ALTER TABLE platform.installation_approval_requests ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_approval_requests FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_approval_requests_tenant ON platform.installation_approval_requests
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_approval_requests FROM PUBLIC;

        CREATE FUNCTION platform.request_installation_approval(p_installation uuid,p_issuer text,p_subject text,p_revision bigint,p_hash text,
          p_schemas text[],p_scopes text[],p_origins text[],p_correlation uuid)
        RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_tenant uuid; v_id uuid; v_phase text; v_revision bigint; v_hash text; v_requested_scopes text[]; v_requested_origins text[];
          v_schema_origins text[]; v_hashes text[]; v_verified boolean; s_schemas text[]; s_scopes text[]; s_origins text[];
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'approval request requires read committed'; END IF;
          BEGIN v_tenant:=NULLIF(current_setting('crm.tenant_id',true),'')::uuid; EXCEPTION WHEN invalid_text_representation THEN RETURN NULL; END;
          IF v_tenant IS NULL OR p_installation IS NULL OR p_issuer IS NULL OR p_subject IS NULL OR p_revision IS NULL OR p_revision<=0
            OR p_hash IS NULL OR p_hash !~ '^[a-f0-9]{64}$' OR p_schemas IS NULL OR p_scopes IS NULL OR p_origins IS NULL
            OR p_correlation IS NULL OR p_correlation='00000000-0000-0000-0000-000000000000'::uuid
            OR cardinality(p_schemas)>1024 OR cardinality(p_scopes)>1024 OR cardinality(p_origins)>1024
            OR array_position(p_schemas,NULL) IS NOT NULL OR array_position(p_scopes,NULL) IS NOT NULL OR array_position(p_origins,NULL) IS NOT NULL
            OR (SELECT count(DISTINCT x) FROM unnest(p_schemas) x)<>cardinality(p_schemas)
            OR (SELECT count(DISTINCT x) FROM unnest(p_scopes) x)<>cardinality(p_scopes)
            OR (SELECT count(DISTINCT x) FROM unnest(p_origins) x)<>cardinality(p_origins)
            OR EXISTS(SELECT FROM unnest(p_schemas) x WHERE x !~ '^[a-f0-9]{64}$')
            OR EXISTS(SELECT FROM unnest(p_scopes) x WHERE x !~ '^[a-z][a-zA-Z0-9.-]{0,127}$')
            OR EXISTS(SELECT FROM unnest(p_origins) x WHERE NOT platform.is_canonical_installation_origin(x)) THEN RETURN NULL; END IF;
          IF NOT platform.lock_installation_consent_actors(v_tenant,p_installation,p_issuer,p_subject) THEN RETURN NULL; END IF;
          SELECT i.phase,i.revision,s.manifest_hash,s.requested_scopes,s.requested_origins,s.schema_origins,s.schemas_verified
            INTO v_phase,v_revision,v_hash,v_requested_scopes,v_requested_origins,v_schema_origins,v_verified
            FROM platform.installations i JOIN platform.installation_manifest_snapshots s ON s.tenant_id=i.tenant_id AND s.installation_id=i.id
            WHERE i.tenant_id=v_tenant AND i.id=p_installation FOR UPDATE OF i;
          IF NOT FOUND OR v_phase<>'pending_approval' OR v_revision<>p_revision OR v_hash<>p_hash OR NOT v_verified THEN RETURN NULL; END IF;
          SELECT coalesce(array_agg(DISTINCT s.sha256),ARRAY[]::text[]) INTO v_hashes FROM platform.installation_schema_snapshots s
            WHERE s.tenant_id=v_tenant AND s.installation_id=p_installation;
          IF NOT (p_schemas @> v_hashes AND p_schemas <@ v_hashes) OR NOT (p_scopes <@ v_requested_scopes)
            OR NOT (p_origins <@ v_requested_origins) OR NOT (v_schema_origins <@ p_origins) THEN RETURN NULL; END IF;
          SELECT coalesce(array_agg(x ORDER BY x COLLATE "C"),ARRAY[]::text[]) INTO s_schemas FROM unnest(p_schemas) x;
          SELECT coalesce(array_agg(x ORDER BY x COLLATE "C"),ARRAY[]::text[]) INTO s_scopes FROM unnest(p_scopes) x;
          SELECT coalesce(array_agg(x ORDER BY x COLLATE "C"),ARRAY[]::text[]) INTO s_origins FROM unnest(p_origins) x;
          INSERT INTO platform.installation_approval_requests(tenant_id,id,installation_id,revision,manifest_hash,schema_hashes,scopes,origins,actor_issuer,actor_subject,correlation_id)
            VALUES(v_tenant,gen_random_uuid(),p_installation,p_revision,p_hash,s_schemas,s_scopes,s_origins,p_issuer,p_subject,p_correlation)
            ON CONFLICT(tenant_id,installation_id,revision) DO NOTHING;
          SELECT r.id INTO v_id FROM platform.installation_approval_requests r WHERE r.tenant_id=v_tenant AND r.installation_id=p_installation
            AND r.revision=p_revision AND r.manifest_hash=p_hash AND r.schema_hashes=s_schemas AND r.scopes=s_scopes AND r.origins=s_origins
            AND r.actor_issuer=p_issuer AND r.actor_subject=p_subject;
          RETURN v_id;
        END $f$;

        CREATE FUNCTION platform.peek_installation_approval_request(p_tenant uuid)
        RETURNS TABLE(request_id uuid,installation_id uuid,actor_issuer text,actor_subject text,revision bigint,manifest_hash text,
          schema_hashes text[],scopes text[],origins text[],correlation_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF p_tenant IS NULL OR current_setting('transaction_isolation')<>'read committed' THEN RETURN; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          RETURN QUERY SELECT r.id,r.installation_id,r.actor_issuer,r.actor_subject,r.revision,r.manifest_hash,r.schema_hashes,r.scopes,r.origins,r.correlation_id
            FROM platform.installation_approval_requests r WHERE r.tenant_id=p_tenant AND r.state='pending' ORDER BY r.created_at,r.id LIMIT 1;
        END $f$;

        CREATE FUNCTION platform.finish_installation_approval_request(p_tenant uuid,p_request uuid,p_result text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF p_tenant IS NULL OR p_request IS NULL OR p_result IS NULL OR p_result NOT IN ('accepted','forbidden','not_found','stale','conflict','trust_changed')
            OR current_setting('transaction_isolation')<>'read committed' THEN RETURN false; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          UPDATE platform.installation_approval_requests r SET state=CASE WHEN p_result='accepted' THEN 'completed' ELSE 'failed' END,result=p_result
            WHERE r.tenant_id=p_tenant AND r.id=p_request AND r.state='pending' AND (p_result<>'accepted' OR EXISTS(
              SELECT FROM platform.installation_approvals a JOIN platform.installations i ON i.tenant_id=a.tenant_id AND i.id=a.installation_id
                WHERE a.tenant_id=r.tenant_id AND a.installation_id=r.installation_id AND a.approval_revision=r.revision
                  AND a.manifest_hash=r.manifest_hash AND a.actor_issuer=r.actor_issuer AND a.actor_subject=r.actor_subject
                  AND a.schema_hashes @> r.schema_hashes AND a.schema_hashes <@ r.schema_hashes
                  AND a.granted_scopes @> r.scopes AND a.granted_scopes <@ r.scopes
                  AND a.approved_origins @> r.origins AND a.approved_origins <@ r.origins
                  AND i.active_approval_revision=r.revision AND i.phase='activating'));
          RETURN FOUND;
        END $f$;

        CREATE FUNCTION platform.get_installation_approval_request(p_request uuid,p_issuer text,p_subject text)
        RETURNS TABLE(state text,result text) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_tenant uuid; v_installation uuid;
        BEGIN
          BEGIN v_tenant:=NULLIF(current_setting('crm.tenant_id',true),'')::uuid; EXCEPTION WHEN invalid_text_representation THEN RETURN; END;
          IF v_tenant IS NULL OR p_request IS NULL OR p_issuer IS NULL OR p_subject IS NULL THEN RETURN; END IF;
          SELECT r.installation_id INTO v_installation FROM platform.installation_approval_requests r
            WHERE r.tenant_id=v_tenant AND r.id=p_request AND r.actor_issuer=p_issuer AND r.actor_subject=p_subject;
          IF NOT FOUND OR NOT platform.lock_installation_consent_actors(v_tenant,v_installation,p_issuer,p_subject) THEN RETURN; END IF;
          RETURN QUERY SELECT r.state,r.result FROM platform.installation_approval_requests r
            WHERE r.tenant_id=v_tenant AND r.id=p_request AND r.actor_issuer=p_issuer AND r.actor_subject=p_subject;
        END $f$;
        REVOKE ALL ON FUNCTION platform.request_installation_approval(uuid,text,text,bigint,text,text[],text[],text[],uuid),
          platform.peek_installation_approval_request(uuid),platform.finish_installation_approval_request(uuid,uuid,text),
          platform.get_installation_approval_request(uuid,text,text) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installation_approval_requests IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_approval_requests) THEN RAISE EXCEPTION 'approval requests exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.get_installation_approval_request(uuid,text,text);
        DROP FUNCTION platform.finish_installation_approval_request(uuid,uuid,text);
        DROP FUNCTION platform.peek_installation_approval_request(uuid);
        DROP FUNCTION platform.request_installation_approval(uuid,text,text,bigint,text,text[],text[],text[],uuid);
        DROP TABLE platform.installation_approval_requests;
        """);
}
