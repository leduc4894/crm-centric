using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261130860000_BoundIssuerPreparation")]
public sealed class BoundIssuerPreparation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.issuer_authority_prepared_receipts (
          tenant_id uuid NOT NULL,work_id uuid NOT NULL,claim_token bigint NOT NULL,installation_id uuid NOT NULL,
          approval_revision bigint NOT NULL,trust_revision bigint NOT NULL,operation_ids uuid[] NOT NULL,
          correlation_id uuid NOT NULL,recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY(tenant_id,work_id,claim_token),
          FOREIGN KEY(tenant_id,work_id,claim_token) REFERENCES platform.issuer_authority_lease_bindings(tenant_id,work_id,claim_token)
        );
        ALTER TABLE platform.issuer_authority_prepared_receipts ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.issuer_authority_prepared_receipts FORCE ROW LEVEL SECURITY;
        CREATE POLICY issuer_prepared_tenant ON platform.issuer_authority_prepared_receipts
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.issuer_authority_prepared_receipts FROM PUBLIC;

        CREATE FUNCTION platform.lookup_issuer_preparation_execution(t uuid,installation uuid,work uuid,token bigint,peer bytea)
        RETURNS TABLE(actor_issuer text,actor_subject text,approval_revision bigint,trust_revision bigint,correlation_id uuid)
        LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
          SELECT * FROM platform.resolve_issuer_authority_lease(t,installation,work,token,peer)
        $f$;

        CREATE FUNCTION platform.create_bound_issuer_intent(t uuid,installation uuid,work uuid,token bigint,peer bytea,
          operation uuid,fingerprint text,origin text,realm text,audience text,gate text,scopes text[],correlation uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE binding record;
        BEGIN
          SELECT * INTO binding FROM platform.resolve_issuer_authority_lease(t,installation,work,token,peer);
          IF NOT FOUND THEN RETURN false; END IF;
          RETURN platform.create_installation_issuer_provision_intent(t,installation,work,token,binding.actor_issuer,binding.actor_subject,
              operation,fingerprint,origin,realm,audience,gate,scopes,correlation);
        END $f$;

        CREATE FUNCTION platform.advance_bound_issuer_intent(t uuid,installation uuid,work uuid,token bigint,peer bytea,
          operation uuid,fingerprint text,previous_state text,desired_state text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE binding record;
        BEGIN
          SELECT * INTO binding FROM platform.resolve_issuer_authority_lease(t,installation,work,token,peer);
          IF NOT FOUND THEN RETURN false; END IF;
          RETURN platform.advance_installation_issuer_provision_intent(t,installation,work,token,binding.actor_issuer,binding.actor_subject,
              operation,fingerprint,previous_state,desired_state);
        END $f$;

        CREATE FUNCTION platform.confirm_bound_issuer_preparation(t uuid,installation uuid,work uuid,token bigint,peer bytea,operations uuid[],correlation uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE binding record; challenge record; observed uuid[]; complete boolean; desired uuid[];
        BEGIN
          IF operations IS NULL OR cardinality(operations)>128 OR array_position(operations,NULL) IS NOT NULL OR correlation IS NULL OR
             correlation='00000000-0000-0000-0000-000000000000' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          SELECT * INTO binding FROM platform.resolve_issuer_authority_lease(t,installation,work,token,peer);
          IF NOT FOUND THEN RETURN false; END IF;
          SELECT * INTO challenge FROM platform.get_installation_credential_intent(t,installation,work,token,binding.actor_issuer,binding.actor_subject);
          IF NOT FOUND OR challenge.state<>'stored' OR challenge.vault_version<>1 OR challenge.approval_revision<>binding.approval_revision THEN RETURN false; END IF;
          SELECT ARRAY(SELECT value FROM unnest(operations) value ORDER BY value) INTO desired;
          SELECT coalesce(array_agg(x.operation_id ORDER BY x.operation_id),'{}'::uuid[]),
                 coalesce(bool_and(x.state='client_disabled' AND x.retirement_state='pending'),true)
            INTO observed,complete FROM platform.installation_issuer_provision_intents x
            WHERE x.tenant_id=t AND x.installation_id=installation AND x.work_id=work AND x.challenge_operation_id=challenge.operation_id
              AND x.generation_id=challenge.generation_id AND x.approval_revision=binding.approval_revision
              AND x.actor_issuer=binding.actor_issuer AND x.actor_subject=binding.actor_subject;
          IF observed<>desired OR NOT complete OR NOT EXISTS (SELECT FROM platform.installation_work w WHERE w.tenant_id=t AND w.id=work
             AND w.claim_token=token AND w.lease_until>clock_timestamp()) THEN RETURN false; END IF;
          INSERT INTO platform.issuer_authority_prepared_receipts(tenant_id,work_id,claim_token,installation_id,approval_revision,trust_revision,operation_ids,correlation_id)
            VALUES(t,work,token,installation,binding.approval_revision,binding.trust_revision,observed,correlation) ON CONFLICT DO NOTHING;
          RETURN EXISTS(SELECT FROM platform.issuer_authority_prepared_receipts r WHERE r.tenant_id=t AND r.work_id=work
            AND r.claim_token=token AND r.installation_id=installation AND r.approval_revision=binding.approval_revision
            AND r.trust_revision=binding.trust_revision AND r.operation_ids=observed);
        END $f$;
        REVOKE ALL ON FUNCTION platform.lookup_issuer_preparation_execution(uuid,uuid,uuid,bigint,bytea),
          platform.create_bound_issuer_intent(uuid,uuid,uuid,bigint,bytea,uuid,text,text,text,text,text,text[],uuid),
          platform.advance_bound_issuer_intent(uuid,uuid,uuid,bigint,bytea,uuid,text,text,text),
          platform.confirm_bound_issuer_preparation(uuid,uuid,uuid,bigint,bytea,uuid[],uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $guard$ BEGIN
          IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'issuer downgrade requires read committed' USING ERRCODE='25001'; END IF;
        END $guard$;
        LOCK TABLE platform.issuer_authority_prepared_receipts IN ACCESS EXCLUSIVE MODE;
        DO $guard$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.issuer_authority_prepared_receipts) THEN RAISE EXCEPTION 'issuer preparation receipts exist; use a forward fix'; END IF;
          END LOOP;
        END $guard$;
        DROP FUNCTION platform.confirm_bound_issuer_preparation(uuid,uuid,uuid,bigint,bytea,uuid[],uuid),
          platform.advance_bound_issuer_intent(uuid,uuid,uuid,bigint,bytea,uuid,text,text,text),
          platform.create_bound_issuer_intent(uuid,uuid,uuid,bigint,bytea,uuid,text,text,text,text,text,text[],uuid),
          platform.lookup_issuer_preparation_execution(uuid,uuid,uuid,bigint,bytea);
        DROP TABLE platform.issuer_authority_prepared_receipts;
        """);
}
