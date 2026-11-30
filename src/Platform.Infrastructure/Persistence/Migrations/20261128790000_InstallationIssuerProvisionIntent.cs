using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Durable intent only: no network access, secret, role grant or activation.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128790000_InstallationIssuerProvisionIntent")]
public sealed class InstallationIssuerProvisionIntent : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.installation_issuer_provision_intents (
          tenant_id uuid NOT NULL,installation_id uuid NOT NULL,work_id uuid NOT NULL,challenge_operation_id uuid NOT NULL,
          operation_id uuid NOT NULL,generation_id uuid NOT NULL,approval_revision bigint NOT NULL,actor_issuer text NOT NULL,actor_subject text NOT NULL,
          binding_fingerprint text NOT NULL CHECK(binding_fingerprint ~ '^[a-f0-9]{64}$'),admin_origin text NOT NULL,realm text NOT NULL,
          audience text NOT NULL,gate_audience text NOT NULL,scopes text[] NOT NULL,correlation_id uuid NOT NULL,
          state text NOT NULL DEFAULT 'prepared' CHECK(state IN ('prepared','secret_writing','secret_stored','client_creating','client_disabled')),
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(),PRIMARY KEY(tenant_id,operation_id),
          UNIQUE(tenant_id,installation_id,generation_id,audience),
          FOREIGN KEY(tenant_id,challenge_operation_id) REFERENCES platform.installation_credential_intents(tenant_id,operation_id) ON DELETE RESTRICT,
          FOREIGN KEY(tenant_id,work_id) REFERENCES platform.installation_work(tenant_id,id) ON DELETE RESTRICT
        );
        ALTER TABLE platform.installation_issuer_provision_intents ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_issuer_provision_intents FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_issuer_provision_tenant ON platform.installation_issuer_provision_intents
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_issuer_provision_intents FROM PUBLIC;
        CREATE FUNCTION platform.get_installation_issuer_provision_intent(t uuid,installation uuid,work uuid,token bigint,iss text,sub text,p_audience text)
        RETURNS TABLE(operation_id uuid,generation_id uuid,challenge_operation_id uuid,approval_revision bigint,binding_fingerprint text,
          admin_origin text,realm text,audience text,gate_audience text,scopes text[],correlation_id uuid,state text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE c record;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' THEN RETURN; END IF;
          SELECT * INTO c FROM platform.get_installation_credential_intent(t,installation,work,token,iss,sub);
          IF NOT FOUND OR c.state<>'stored' OR c.vault_version<>1 THEN RETURN; END IF;
          PERFORM set_config('crm.tenant_id',t::text,true);
          RETURN QUERY SELECT x.operation_id,x.generation_id,x.challenge_operation_id,x.approval_revision,x.binding_fingerprint,x.admin_origin,x.realm,x.audience,x.gate_audience,x.scopes,x.correlation_id,x.state
            FROM platform.installation_issuer_provision_intents x WHERE x.tenant_id=t AND x.installation_id=installation AND x.work_id=work
              AND x.generation_id=c.generation_id AND x.challenge_operation_id=c.operation_id AND x.approval_revision=c.approval_revision
              AND x.actor_issuer=iss AND x.actor_subject=sub AND x.audience=p_audience FOR UPDATE;
        END $f$;
        CREATE FUNCTION platform.create_installation_issuer_provision_intent(t uuid,installation uuid,work uuid,token bigint,iss text,sub text,
          operation uuid,fingerprint text,p_admin_origin text,p_realm text,p_audience text,p_gate_audience text,p_scopes text[],correlation uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE c record;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR operation IS NULL OR operation='00000000-0000-0000-0000-000000000000'::uuid OR correlation IS NULL OR correlation='00000000-0000-0000-0000-000000000000'::uuid
            OR fingerprint IS NULL OR fingerprint !~ '^[a-f0-9]{64}$' OR p_admin_origin IS NULL OR p_realm IS NULL OR p_audience IS NULL OR p_gate_audience IS NULL OR p_scopes IS NULL THEN RETURN false; END IF;
          SELECT * INTO c FROM platform.get_installation_credential_intent(t,installation,work,token,iss,sub);
          IF NOT FOUND OR c.state<>'stored' OR c.vault_version<>1 THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true); PERFORM set_config('crm.tenant_id',t::text,true);
          INSERT INTO platform.installation_issuer_provision_intents(tenant_id,installation_id,work_id,challenge_operation_id,operation_id,generation_id,approval_revision,
            actor_issuer,actor_subject,binding_fingerprint,admin_origin,realm,audience,gate_audience,scopes,correlation_id)
            VALUES(t,installation,work,c.operation_id,operation,c.generation_id,c.approval_revision,iss,sub,fingerprint,p_admin_origin,p_realm,p_audience,p_gate_audience,p_scopes,correlation)
            ON CONFLICT DO NOTHING;
          RETURN FOUND;
        END $f$;
        CREATE FUNCTION platform.advance_installation_issuer_provision_intent(t uuid,installation uuid,work uuid,token bigint,iss text,sub text,
          p_operation uuid,p_fingerprint text,p_from text,p_to text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE c record;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on'
            OR p_from IS NULL OR p_to IS NULL OR (p_from,p_to) NOT IN (('prepared','secret_writing'),('secret_writing','secret_stored'),('secret_stored','client_creating'),('client_creating','client_disabled'))
            OR p_operation IS NULL OR p_fingerprint IS NULL THEN RETURN false; END IF;
          SELECT * INTO c FROM platform.get_installation_credential_intent(t,installation,work,token,iss,sub);
          IF NOT FOUND OR c.state<>'stored' OR c.vault_version<>1 THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true); PERFORM set_config('crm.tenant_id',t::text,true);
          UPDATE platform.installation_issuer_provision_intents x SET state=p_to WHERE x.tenant_id=t AND x.installation_id=installation AND x.work_id=work
            AND x.operation_id=p_operation AND x.challenge_operation_id=c.operation_id AND x.generation_id=c.generation_id AND x.approval_revision=c.approval_revision
            AND x.actor_issuer=iss AND x.actor_subject=sub AND x.binding_fingerprint=p_fingerprint AND x.state=p_from;
          RETURN FOUND;
        END $f$;
        REVOKE ALL ON FUNCTION platform.get_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,text),
          platform.create_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,uuid,text,text,text,text,text,text[],uuid),
          platform.advance_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,uuid,text,text,text) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installation_issuer_provision_intents IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_issuer_provision_intents) THEN RAISE EXCEPTION 'issuer provisioning intent exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.advance_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,uuid,text,text,text);
        DROP FUNCTION platform.create_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,uuid,text,text,text,text,text,text[],uuid);
        DROP FUNCTION platform.get_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,text);
        DROP TABLE platform.installation_issuer_provision_intents;
        """);
}
