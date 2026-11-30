using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261130890000_PreparationRetirementReceipts")]
public sealed class PreparationRetirementReceipts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.preparation_retirement_enrollments (
          tenant_id uuid NOT NULL REFERENCES platform.tenants(id),login_oid oid NOT NULL,login_name name NOT NULL,
          revoked_at timestamptz,PRIMARY KEY(tenant_id,login_oid)
        );
        ALTER TABLE platform.preparation_retirement_enrollments ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.preparation_retirement_enrollments FORCE ROW LEVEL SECURITY;
        CREATE POLICY preparation_retirement_enrollment_tenant ON platform.preparation_retirement_enrollments
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.preparation_retirement_enrollments FROM PUBLIC;
        CREATE TABLE platform.preparation_retirement_receipts (
          tenant_id uuid NOT NULL, disable_operation uuid NOT NULL, generation_id uuid NOT NULL,
          effect_operation uuid NOT NULL, purpose text NOT NULL CHECK(purpose IN ('challenge','issuer-client')),
          binding_fingerprint text NOT NULL CHECK(binding_fingerprint ~ '^[a-f0-9]{64}$'),
          observation text NOT NULL CHECK(observation IN ('client_disabled','vault_bound_v1','vault_retired_v1')),
          correlation_id uuid NOT NULL, observed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY(tenant_id,disable_operation,purpose,effect_operation,observation),
          FOREIGN KEY(tenant_id,disable_operation) REFERENCES platform.installation_disable_intents(tenant_id,operation_id) ON DELETE RESTRICT
        );
        ALTER TABLE platform.preparation_retirement_receipts ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.preparation_retirement_receipts FORCE ROW LEVEL SECURITY;
        CREATE POLICY preparation_retirement_tenant ON platform.preparation_retirement_receipts
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.preparation_retirement_receipts FROM PUBLIC;

        CREATE FUNCTION platform.next_preparation_retirement(t uuid,installation uuid,revision bigint)
        RETURNS TABLE(disable_operation uuid,correlation uuid,generation uuid,effect uuid,purpose text,fingerprint text,
                      observation text,admin_origin text,realm text,audience text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE d record;
        BEGIN
          IF t IS DISTINCT FROM NULLIF(current_setting('crm.tenant_id',true),'')::uuid OR current_setting('transaction_isolation')<>'read committed'
             OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' THEN RETURN; END IF;
          PERFORM FROM platform.preparation_retirement_enrollments e JOIN pg_catalog.pg_roles r ON r.oid=e.login_oid AND r.rolname=e.login_name
            WHERE e.tenant_id=t AND e.revoked_at IS NULL AND r.rolname=session_user FOR SHARE OF e;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT x.operation_id,x.generation_id,x.correlation_id,x.approval_revision,c.operation_id AS credential,c.binding_fingerprint
            INTO d FROM platform.installations i JOIN platform.installation_disable_intents x ON x.tenant_id=i.tenant_id AND x.installation_id=i.id
            JOIN platform.installation_credential_intents c ON c.tenant_id=x.tenant_id AND c.installation_id=x.installation_id
              AND c.approval_revision=x.approval_revision AND c.generation_id=x.generation_id
            WHERE i.tenant_id=t AND i.id=installation AND i.phase='disabled' AND i.revision-1=$3
              AND i.active_generation_id IS NULL AND i.active_approval_revision=x.approval_revision AND x.requested_revision=$3
              AND x.preparation_cancellation AND x.state='pending' FOR UPDATE OF i,x;
          IF NOT FOUND THEN RETURN; END IF;
          IF EXISTS(SELECT FROM platform.installation_issuer_provision_intents x WHERE x.tenant_id=t AND
              ((x.challenge_operation_id=d.credential AND (x.installation_id,x.generation_id,x.approval_revision)
                 IS DISTINCT FROM (installation,d.generation_id,d.approval_revision))
              OR (x.installation_id=installation AND x.generation_id=d.generation_id AND x.challenge_operation_id<>d.credential))) THEN RETURN; END IF;
          RETURN QUERY WITH effects AS (
            SELECT d.credential AS op,'challenge'::text AS kind,d.binding_fingerprint AS fp,
                   false AS check_client,NULL::text AS origin,NULL::text AS realm_name,NULL::text AS aud
            UNION ALL
            SELECT x.operation_id,'issuer-client',x.binding_fingerprint,x.state IN ('client_creating','client_disabled'),x.admin_origin,x.realm,x.audience
              FROM platform.installation_issuer_provision_intents x WHERE x.tenant_id=t AND x.installation_id=installation
              AND x.challenge_operation_id=d.credential AND x.generation_id=d.generation_id AND x.state<>'prepared'
          )
          SELECT d.operation_id,d.correlation_id,d.generation_id,e.op,e.kind,e.fp,s.step,e.origin,e.realm_name,e.aud
            FROM effects e CROSS JOIN (VALUES (1,'client_disabled'),(2,'vault_bound_v1'),(3,'vault_retired_v1')) s(n,step)
            WHERE (s.n<>1 OR e.check_client) AND NOT EXISTS(
              SELECT FROM platform.preparation_retirement_receipts r WHERE r.tenant_id=t AND r.disable_operation=d.operation_id
              AND r.generation_id=d.generation_id AND r.effect_operation=e.op AND r.purpose=e.kind AND r.binding_fingerprint=e.fp AND r.observation=s.step)
            ORDER BY e.kind,e.op,s.n LIMIT 1;
          IF NOT FOUND THEN
            RETURN QUERY SELECT d.operation_id,d.correlation_id,d.generation_id,NULL::uuid,NULL::text,NULL::text,'observed'::text,NULL::text,NULL::text,NULL::text;
          END IF;
        END $f$;

        CREATE FUNCTION platform.record_preparation_retirement(t uuid,installation uuid,revision bigint,op uuid,gen uuid,item uuid,kind text,fp text,step text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE v record;
        BEGIN
          SELECT * INTO v FROM platform.next_preparation_retirement(t,installation,revision);
          IF NOT FOUND OR v.observation='observed' OR (v.disable_operation,v.generation,v.effect,v.purpose,v.fingerprint,v.observation)
            IS DISTINCT FROM (op,gen,item,kind,fp,step) THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          INSERT INTO platform.preparation_retirement_receipts(tenant_id,disable_operation,generation_id,effect_operation,purpose,binding_fingerprint,observation,correlation_id)
            VALUES(t,op,gen,item,kind,fp,step,v.correlation);
          RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION platform.next_preparation_retirement(uuid,uuid,bigint),
          platform.record_preparation_retirement(uuid,uuid,bigint,uuid,uuid,uuid,text,text,text) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.preparation_retirement_enrollments,platform.preparation_retirement_receipts IN ACCESS EXCLUSIVE MODE;
        DO $f$ DECLARE t record; BEGIN
          IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'retirement downgrade requires read committed'; END IF;
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.preparation_retirement_receipts) OR EXISTS(SELECT FROM platform.preparation_retirement_enrollments) THEN RAISE EXCEPTION 'retirement observations exist; use a forward fix'; END IF;
          END LOOP;
        END $f$;
        DROP FUNCTION platform.record_preparation_retirement(uuid,uuid,bigint,uuid,uuid,uuid,text,text,text);
        DROP FUNCTION platform.next_preparation_retirement(uuid,uuid,bigint);
        DROP TABLE platform.preparation_retirement_receipts,platform.preparation_retirement_enrollments;
        """);
}
