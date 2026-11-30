using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261130870000_IssuerReceiptAudienceProof")]
public sealed class IssuerReceiptAudienceProof : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $guard$ DECLARE item record; BEGIN
          IF current_setting('transaction_isolation')<>'read committed' THEN
            RAISE EXCEPTION 'receipt hardening requires read committed' USING ERRCODE='25001';
          END IF;
          LOCK TABLE platform.issuer_authority_prepared_receipts IN ACCESS EXCLUSIVE MODE;
          FOR item IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',item.id::text,true);
            IF EXISTS(SELECT FROM platform.issuer_authority_prepared_receipts) THEN
              RAISE EXCEPTION 'existing receipts require independent approval review';
            END IF;
          END LOOP;
        END $guard$;
        -- The proof and credential readers subsequently lock both rows FOR UPDATE.
        -- Concurrent readers must acquire that same mode before either can upgrade.
        DO $locks$ DECLARE definition text; previous text:='FOR SHARE OF e,h,i,w,a'; BEGIN
          SELECT pg_get_functiondef('platform.resolve_issuer_authority_lease(uuid,uuid,uuid,bigint,bytea)'::regprocedure) INTO definition;
          IF strpos(definition,previous)=0 THEN RAISE EXCEPTION 'unexpected authority lock order'; END IF;
          EXECUTE replace(definition,previous,'FOR UPDATE OF i,w FOR SHARE OF e,h,a');
        END $locks$;
        CREATE OR REPLACE FUNCTION platform.confirm_bound_issuer_preparation(t uuid,installation uuid,work uuid,token bigint,peer bytea,operations uuid[],correlation uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE binding record; challenge record; observed uuid[]; complete boolean; desired uuid[];
                manifest jsonb; approved_scopes text[]; approved_origins text[]; base_origin text;
                action jsonb; destination text; expected text[]:='{}'::text[]; actual text[];
        BEGIN
          IF operations IS NULL OR cardinality(operations)>128 OR array_position(operations,NULL) IS NOT NULL OR correlation IS NULL OR
             correlation='00000000-0000-0000-0000-000000000000' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true);
          SELECT * INTO binding FROM platform.resolve_issuer_authority_lease(t,installation,work,token,peer);
          IF NOT FOUND THEN RETURN false; END IF;
          SELECT * INTO challenge FROM platform.get_installation_credential_intent(t,installation,work,token,binding.actor_issuer,binding.actor_subject);
          IF NOT FOUND OR challenge.state<>'stored' OR challenge.vault_version<>1 OR challenge.approval_revision<>binding.approval_revision THEN RETURN false; END IF;
          SELECT convert_from(s.manifest_bytes,'UTF8')::jsonb,a.granted_scopes,a.approved_origins
            INTO manifest,approved_scopes,approved_origins
            FROM platform.installation_approvals a JOIN platform.installation_manifest_snapshots s
              ON s.tenant_id=a.tenant_id AND s.installation_id=a.installation_id AND s.manifest_hash=a.manifest_hash
            WHERE a.tenant_id=t AND a.installation_id=installation AND a.approval_revision=binding.approval_revision
              AND encode(sha256(s.manifest_bytes),'hex')=a.manifest_hash;
          IF NOT FOUND OR jsonb_typeof(manifest)<>'object' THEN RETURN false; END IF;
          base_origin:=substring(manifest->>'baseUrl' from '^(https://[^/?#]+)');
          IF NOT platform.is_canonical_installation_origin(base_origin) THEN RETURN false; END IF;
          FOR action IN SELECT value FROM jsonb_array_elements(manifest->'actions') LOOP
            IF jsonb_typeof(action->'requiredScopes') IS DISTINCT FROM 'array' THEN RETURN false; END IF;
            IF NOT ARRAY(SELECT jsonb_array_elements_text(action->'requiredScopes')) <@ approved_scopes THEN CONTINUE; END IF;
            destination:=substring(action->>'endpoint' from '^(https://[^/?#]+)');
            IF NOT platform.is_canonical_installation_origin(destination) OR
               (destination<>base_origin AND NOT destination=ANY(approved_origins)) THEN RETURN false; END IF;
            IF NOT destination=ANY(expected) THEN expected:=array_append(expected,destination); END IF;
          END LOOP;
          SELECT ARRAY(SELECT value FROM unnest(operations) value ORDER BY value) INTO desired;
          SELECT coalesce(array_agg(x.operation_id ORDER BY x.operation_id),'{}'::uuid[]),
                 coalesce(array_agg(x.audience),'{}'::text[]),
                 coalesce(bool_and(x.state='client_disabled' AND x.retirement_state='pending'),true)
            INTO observed,actual,complete FROM platform.installation_issuer_provision_intents x
            WHERE x.tenant_id=t AND x.installation_id=installation AND x.work_id=work AND x.challenge_operation_id=challenge.operation_id
              AND x.generation_id=challenge.generation_id AND x.approval_revision=binding.approval_revision
              AND x.actor_issuer=binding.actor_issuer AND x.actor_subject=binding.actor_subject;
          IF observed<>desired OR cardinality(actual)<>cardinality(expected) OR NOT actual @> expected OR NOT complete OR NOT EXISTS (SELECT FROM platform.installation_work w WHERE w.tenant_id=t AND w.id=work
             AND w.claim_token=token AND w.lease_until>clock_timestamp()) THEN RETURN false; END IF;
          INSERT INTO platform.issuer_authority_prepared_receipts(tenant_id,work_id,claim_token,installation_id,approval_revision,trust_revision,operation_ids,correlation_id)
            VALUES(t,work,token,installation,binding.approval_revision,binding.trust_revision,observed,correlation) ON CONFLICT DO NOTHING;
          RETURN EXISTS(SELECT FROM platform.issuer_authority_prepared_receipts r WHERE r.tenant_id=t AND r.work_id=work
            AND r.claim_token=token AND r.installation_id=installation AND r.approval_revision=binding.approval_revision
            AND r.trust_revision=binding.trust_revision AND r.operation_ids=observed);
        END $f$;
        """);

    // Removing this guard would let an older executor record an incomplete approval.
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
