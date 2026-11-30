using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128800000_InstallationIssuerSecretRetirement")]
public sealed class InstallationIssuerSecretRetirement : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installation_issuer_provision_intents ADD COLUMN retirement_state text NOT NULL DEFAULT 'pending'
          CHECK(retirement_state IN ('pending','issuer_revoked','retiring','retired'));
        CREATE FUNCTION platform.get_disable_issuer_secret(t uuid,operation uuid,token bigint)
        RETURNS TABLE(issuer_operation uuid,generation_id uuid,binding_fingerprint text,provision_state text,retirement_state text,admin_origin text,realm text,audience text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v record;
        BEGIN
          SELECT * INTO v FROM platform.lock_installation_disable_lease(t,operation,token);
          IF NOT FOUND OR v.issuer_revoked_at IS NULL THEN RETURN; END IF;
          RETURN QUERY SELECT x.operation_id,x.generation_id,x.binding_fingerprint,x.state,x.retirement_state,x.admin_origin,x.realm,x.audience
            FROM platform.installation_issuer_provision_intents x WHERE x.tenant_id=t AND x.installation_id=v.installation_id AND x.retirement_state<>'retired'
            ORDER BY x.created_at,x.operation_id FOR UPDATE LIMIT 1;
        END $f$;
        CREATE FUNCTION platform.advance_disable_issuer_secret(t uuid,operation uuid,token bigint,issuer_operation uuid,p_from text,p_to text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v record;
        BEGIN
          IF p_from IS NULL OR p_to IS NULL OR (p_from,p_to) NOT IN (('pending','issuer_revoked'),('issuer_revoked','retiring'),('retiring','retired'),('pending','retired')) THEN RETURN false; END IF;
          SELECT * INTO v FROM platform.lock_installation_disable_lease(t,operation,token);
          IF NOT FOUND OR v.issuer_revoked_at IS NULL THEN RETURN false; END IF;
          UPDATE platform.installation_issuer_provision_intents x SET retirement_state=p_to
            WHERE x.tenant_id=t AND x.installation_id=v.installation_id AND x.operation_id=issuer_operation AND x.retirement_state=p_from
              AND (p_from<>'pending' OR p_to<>'retired' OR x.state='prepared');
          IF FOUND AND p_to='retired' THEN
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
              VALUES(gen_random_uuid(),t,v.actor_issuer,v.actor_subject,'installation.vault_retired',v.installation_id,'Vault issuer credential retired',v.correlation_id::text);
          END IF;
          RETURN FOUND;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.finish_installation_disable(t uuid,operation uuid,token bigint)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v record;
        BEGIN
          SELECT * INTO v FROM platform.lock_installation_disable_lease(t,operation,token);
          IF NOT FOUND OR v.issuer_revoked_at IS NULL OR v.vault_retired_at IS NULL OR EXISTS(
            SELECT FROM platform.installation_issuer_provision_intents x WHERE x.tenant_id=t AND x.installation_id=v.installation_id AND x.retirement_state<>'retired') THEN RETURN false; END IF;
          UPDATE platform.installation_disable_intents d SET state='completed',lease_until=NULL,updated_at=clock_timestamp() WHERE d.tenant_id=t AND d.operation_id=operation;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,v.actor_issuer,v.actor_subject,'installation.disabled',v.installation_id,'Installation disabled after credential retirement',v.correlation_id::text);
          RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION platform.get_disable_issuer_secret(uuid,uuid,bigint),platform.advance_disable_issuer_secret(uuid,uuid,bigint,uuid,text,text) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installation_issuer_provision_intents IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_issuer_provision_intents) THEN RAISE EXCEPTION 'issuer retirement data exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        CREATE OR REPLACE FUNCTION platform.finish_installation_disable(t uuid,operation uuid,token bigint)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v record;
        BEGIN
          SELECT * INTO v FROM platform.lock_installation_disable_lease(t,operation,token);
          IF NOT FOUND OR v.issuer_revoked_at IS NULL OR v.vault_retired_at IS NULL THEN RETURN false; END IF;
          UPDATE platform.installation_disable_intents d SET state='completed',lease_until=NULL,updated_at=clock_timestamp() WHERE d.tenant_id=t AND d.operation_id=operation;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,v.actor_issuer,v.actor_subject,'installation.disabled',v.installation_id,'Installation disabled after credential retirement',v.correlation_id::text);
          RETURN true;
        END $f$;
        DROP FUNCTION platform.advance_disable_issuer_secret(uuid,uuid,bigint,uuid,text,text);
        DROP FUNCTION platform.get_disable_issuer_secret(uuid,uuid,bigint);
        ALTER TABLE platform.installation_issuer_provision_intents DROP COLUMN retirement_state;
        """);
}
