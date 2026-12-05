using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201029000_TrustBoundApproval")]
public sealed class TrustBoundApproval : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        CREATE TABLE integration.installation_challenges (
            tenant_id uuid NOT NULL, installation_id uuid NOT NULL, approval_revision bigint NOT NULL,
            operation_id uuid NOT NULL DEFAULT gen_random_uuid(), challenge_id uuid NOT NULL DEFAULT gen_random_uuid(),
            module_id text NOT NULL, signing_key text NOT NULL, anchor_revision bigint NOT NULL, fingerprint bytea NOT NULL,
            origin text NOT NULL, manifest_url text NOT NULL, manifest_hash bytea NOT NULL, granted_scopes text[] NOT NULL,
            source text NOT NULL, credential_reference uuid NOT NULL, credential_operation uuid NOT NULL, key_id text NOT NULL,
            nonce bytea NOT NULL CHECK(octet_length(nonce)=32), issued_at bigint NOT NULL, expires_at bigint NOT NULL,
            attempts integer NOT NULL DEFAULT 0 CHECK(attempts BETWEEN 0 AND 3),
            status text NOT NULL DEFAULT 'pending' CHECK(status IN ('pending','invalidated')),
            correlation_id uuid NOT NULL, CHECK(expires_at=issued_at+300),
            PRIMARY KEY(tenant_id,operation_id), UNIQUE(challenge_id), UNIQUE(tenant_id,installation_id,approval_revision),
            FOREIGN KEY(tenant_id,installation_id,manifest_hash) REFERENCES integration.manifest_snapshots,
            FOREIGN KEY(tenant_id,credential_reference) REFERENCES integration.credential_bindings(tenant_id,reference_id),
            FOREIGN KEY(module_id,signing_key) REFERENCES integration.publisher_anchors);
        ALTER TABLE integration.installation_challenges ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.installation_challenges FORCE ROW LEVEL SECURITY;
        CREATE POLICY challenge_tenant ON integration.installation_challenges
            USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);

        CREATE FUNCTION platform.approval_evidence(t uuid,i uuid,v bigint,iss text,sub text)
        RETURNS TABLE(manifest bytea,sidecar bytea,source text,origin text,module text,signing_key text,public_key bytea,
            fingerprint bytea,anchor_revision bigint)
        LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT s.manifest,p.sidecar,r.manifest_url,w.verified_origin,p.module_id,p.key_id,a.public_key,a.fingerprint,a.revision
            FROM integration.installations x
            JOIN integration.install_requests r ON (r.tenant_id,r.installation_id)=(x.tenant_id,x.id)
            JOIN integration.discovery_work w ON (w.tenant_id,w.installation_id)=(r.tenant_id,r.installation_id)
            JOIN integration.manifest_snapshots s ON (s.tenant_id,s.installation_id,s.manifest_hash)=(x.tenant_id,x.id,x.candidate_hash)
            JOIN integration.manifest_proofs p ON (p.tenant_id,p.installation_id,p.manifest_hash)=(s.tenant_id,s.installation_id,s.manifest_hash)
            JOIN integration.publisher_anchors a ON (a.module_id,a.key_id,a.fingerprint)=(p.module_id,p.key_id,p.key_fingerprint)
            WHERE platform.binding_manager(t,iss,sub) AND x.tenant_id=t AND x.id=i AND x.revision=v
                AND x.state='pending_approval' AND w.status='completed' AND w.verified_origin=ANY(a.allowed_origins)
                AND w.anchor_revision=a.revision AND NOT a.revoked AND p.manifest_source=r.manifest_url
                AND p.actor_issuer=r.actor_issuer AND p.actor_subject=r.actor_subject
        $f$;

        {{ApprovalFinalizer(checkExpiry: false)}}
        CREATE FUNCTION integration.invalidate_installation_challenge() RETURNS trigger
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            UPDATE integration.installation_challenges SET status='invalidated'
                WHERE tenant_id=NEW.tenant_id AND installation_id=NEW.id AND status='pending';
            RETURN NEW;
        END $f$;
        CREATE TRIGGER invalidate_installation_challenge AFTER UPDATE OF state ON integration.installations
            FOR EACH ROW WHEN (NEW.state IN ('disabled','uninstalled')) EXECUTE FUNCTION integration.invalidate_installation_challenge();
        REVOKE ALL ON FUNCTION integration.invalidate_installation_challenge(),platform.approval_evidence(uuid,uuid,bigint,text,text),
            platform.commit_install_approval(uuid,uuid,bigint,text,text,bytea,text[],text,text,bytea,bytea,text,text,bigint,bytea,bytea,uuid) FROM PUBLIC;
        """);

    internal static string ApprovalFinalizer(bool checkExpiry) => $$"""
        CREATE {{(checkExpiry ? "OR REPLACE " : "")}}FUNCTION platform.commit_install_approval(t uuid,i uuid,v bigint,iss text,sub text,h bytea,grants text[],
            url text,canonical text,m bytea,envelope bytea,publisher text,k text,av bigint,fp bytea,n bytea,c uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE installation integration.installations; key_binding integration.credential_bindings;
            permissions jsonb; issued bigint; response text; live boolean;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN 'TENANT_ACCESS_DENIED'; END IF;
            PERFORM FROM integration.publisher_anchors a WHERE a.module_id=publisher AND a.key_id=k
                AND a.revision=av AND a.fingerprint=fp AND NOT a.revoked AND canonical=ANY(a.allowed_origins) FOR UPDATE;
            live := FOUND;
            SELECT * INTO installation FROM integration.installations WHERE tenant_id=t AND id=i FOR UPDATE;
            IF NOT FOUND THEN RETURN 'NOT_FOUND'; END IF;
            IF installation.revision IS DISTINCT FROM v THEN RETURN 'VERSION_CONFLICT'; END IF;
            IF installation.state<>'pending_approval' OR installation.approved_hash IS NOT NULL THEN RETURN 'INSTALLATION_STATE_INVALID'; END IF;
            IF NOT live THEN RETURN 'PUBLISHER_TRUST_UNAVAILABLE'; END IF;
            IF installation.candidate_hash IS DISTINCT FROM h OR sha256(m) IS DISTINCT FROM h THEN RETURN 'INSTALLATION_SNAPSHOT_MISMATCH'; END IF;
            IF NOT EXISTS(SELECT FROM platform.approval_evidence(t,i,v,iss,sub) e
                WHERE e.manifest=m AND e.sidecar=envelope AND e.source=url AND e.origin=canonical AND e.module=publisher
                    AND e.signing_key=k AND e.fingerprint=fp AND e.anchor_revision=av)
                THEN RETURN 'PUBLISHER_TRUST_UNAVAILABLE'; END IF;
            permissions := convert_from(m,'UTF8')::jsonb->'permissions';
            IF jsonb_typeof(permissions) IS DISTINCT FROM 'array' OR grants IS NULL
                OR cardinality(grants)<>(SELECT count(DISTINCT scope) FROM unnest(grants) scope)
                OR EXISTS(SELECT FROM unnest(grants) scope WHERE NOT permissions ? scope) THEN RETURN 'INSTALLATION_SCOPE_DENIED'; END IF;

            -- Confirmation also takes the installation lock. Abort on ambiguous bindings.
            BEGIN
                SELECT * INTO STRICT key_binding FROM integration.credential_bindings b
                    WHERE b.tenant_id=t AND b.installation_id=i AND b.direction='inbound' AND b.predecessor IS NULL
                    AND b.status='proof_ready' AND b.proof_storage_version=1 AND b.revoked_at IS NULL{{(checkExpiry ? " AND (b.expires_at IS NULL OR b.expires_at>clock_timestamp())" : "")}} FOR UPDATE;
            EXCEPTION WHEN no_data_found OR too_many_rows THEN RETURN 'INSTALLATION_PROOF_KEY_UNAVAILABLE';
            END;
            {{(checkExpiry ? "IF key_binding.expires_at<=clock_timestamp() THEN RETURN 'INSTALLATION_PROOF_KEY_UNAVAILABLE'; END IF;" : "")}}
            issued := floor(extract(epoch FROM clock_timestamp()))::bigint;
            UPDATE integration.installations SET revision=v+1,approved_hash=h,granted_scopes=grants WHERE tenant_id=t AND id=i;
            INSERT INTO integration.installation_challenges(tenant_id,installation_id,approval_revision,module_id,signing_key,
                anchor_revision,fingerprint,origin,manifest_url,manifest_hash,granted_scopes,source,credential_reference,
                credential_operation,key_id,nonce,issued_at,expires_at,correlation_id)
                VALUES(t,i,v+1,publisher,k,av,fp,canonical,url,h,grants,'/modules/'||publisher||'/installations/'||i,
                    key_binding.reference_id,key_binding.operation_id,key_binding.key_id,n,issued,issued+300,c);
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,iss,sub,'installation.approved',i,
                    jsonb_build_object('manifestHash',encode(h,'hex'),'grantCount',cardinality(grants),'revision',v+1),c::text);
            SELECT d.detail::text INTO STRICT response FROM platform.installation_details(t,i,NULL,1,iss,sub) d;
            IF response IS NULL THEN RAISE EXCEPTION 'INSTALLATION_CLASSIFICATION_REQUIRED'; END IF;
            RETURN response;
        END $f$;
        """;

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.installation_challenges IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.installation_challenges NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.installation_challenges) THEN RAISE EXCEPTION 'retain approval and challenge history'; END IF;
        END $f$;
        DROP TRIGGER invalidate_installation_challenge ON integration.installations;
        DROP FUNCTION integration.invalidate_installation_challenge(),platform.approval_evidence(uuid,uuid,bigint,text,text),
            platform.commit_install_approval(uuid,uuid,bigint,text,text,bytea,text[],text,text,bytea,bytea,text,text,bigint,bytea,bytea,uuid);
        DROP TABLE integration.installation_challenges;
        """);
}
