using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128460000_InstallationConsentProcessing")]
public sealed class InstallationConsentProcessing : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installation_consent_requests ADD COLUMN result text;
        ALTER TABLE platform.installation_consent_requests ADD CONSTRAINT installation_consent_request_result_check CHECK (
          (state IN ('pending','leased') AND result IS NULL) OR
          (state='completed' AND result='accepted') OR
          (state='failed' AND result IN ('forbidden','not_found','stale','conflict','trust_changed'))
        );
        CREATE FUNCTION platform.peek_installation_consent_request(p_tenant uuid)
        RETURNS TABLE(request_id uuid,installation_id uuid,actor_issuer text,actor_subject text,revision bigint,manifest_hash text,origins text[],correlation_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF p_tenant IS NULL OR current_setting('transaction_isolation')<>'read committed' THEN RETURN; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          RETURN QUERY SELECT r.id,r.installation_id,r.actor_issuer,r.actor_subject,r.revision,r.manifest_hash,r.origins,r.correlation_id
            FROM platform.installation_consent_requests r WHERE r.tenant_id=p_tenant AND r.state='pending'
            ORDER BY r.created_at,r.id LIMIT 1;
        END $f$;
        CREATE FUNCTION platform.finish_installation_consent_request(p_tenant uuid,p_request uuid,p_result text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF p_tenant IS NULL OR p_request IS NULL OR p_result IS NULL OR
            p_result NOT IN ('accepted','forbidden','not_found','stale','conflict','trust_changed') OR
            current_setting('transaction_isolation')<>'read committed' THEN RETURN false; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          UPDATE platform.installation_consent_requests r SET state=CASE WHEN p_result='accepted' THEN 'completed' ELSE 'failed' END,result=p_result
            WHERE r.tenant_id=p_tenant AND r.id=p_request AND r.state='pending' AND
              (p_result<>'accepted' OR EXISTS(SELECT FROM platform.installation_egress_consents c
                JOIN platform.installations i ON i.tenant_id=c.tenant_id AND i.id=c.installation_id
                WHERE c.tenant_id=r.tenant_id AND c.installation_id=r.installation_id AND c.consent_revision=r.revision
                  AND c.manifest_hash=r.manifest_hash AND c.actor_issuer=r.actor_issuer AND c.actor_subject=r.actor_subject
                  AND c.approved_origins @> r.origins AND c.approved_origins <@ r.origins
                  AND i.active_consent_revision=r.revision AND i.phase='fetching_schemas'));
          RETURN FOUND;
        END $f$;
        CREATE FUNCTION platform.get_installation_consent_request(p_request uuid,p_issuer text,p_subject text)
        RETURNS TABLE(state text,result text) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_tenant uuid; v_installation uuid;
        BEGIN
          BEGIN v_tenant:=NULLIF(current_setting('crm.tenant_id',true),'')::uuid;
          EXCEPTION WHEN invalid_text_representation THEN RETURN; END;
          IF v_tenant IS NULL OR p_request IS NULL OR p_issuer IS NULL OR p_subject IS NULL THEN RETURN; END IF;
          SELECT r.installation_id INTO v_installation FROM platform.installation_consent_requests r
            WHERE r.tenant_id=v_tenant AND r.id=p_request AND r.actor_issuer=p_issuer AND r.actor_subject=p_subject;
          IF NOT FOUND OR NOT platform.lock_installation_consent_actors(v_tenant,v_installation,p_issuer,p_subject) THEN RETURN; END IF;
          RETURN QUERY SELECT r.state,r.result FROM platform.installation_consent_requests r
            WHERE r.tenant_id=v_tenant AND r.id=p_request AND r.actor_issuer=p_issuer AND r.actor_subject=p_subject;
        END $f$;
        REVOKE ALL ON FUNCTION platform.peek_installation_consent_request(uuid),platform.finish_installation_consent_request(uuid,uuid,text),
          platform.get_installation_consent_request(uuid,text,text) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installation_consent_requests IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_consent_requests WHERE result IS NOT NULL) THEN RAISE EXCEPTION 'consent results exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.get_installation_consent_request(uuid,text,text);
        DROP FUNCTION platform.finish_installation_consent_request(uuid,uuid,text);
        DROP FUNCTION platform.peek_installation_consent_request(uuid);
        ALTER TABLE platform.installation_consent_requests DROP CONSTRAINT installation_consent_request_result_check,DROP COLUMN result;
        """);
}
