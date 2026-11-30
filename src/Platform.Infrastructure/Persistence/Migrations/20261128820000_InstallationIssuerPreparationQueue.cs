using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128820000_InstallationIssuerPreparationQueue")]
public sealed class InstallationIssuerPreparationQueue : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installation_work ADD COLUMN issuer_prepared_revision bigint,
          ADD COLUMN issuer_attempt integer NOT NULL DEFAULT 0 CHECK(issuer_attempt BETWEEN 0 AND 12);
        CREATE FUNCTION platform.list_issuer_preparation_tenants(p_after uuid,p_limit integer)
        RETURNS TABLE(tenant_id uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF p_limit IS NULL OR p_limit<1 OR p_limit>100 THEN RAISE EXCEPTION 'invalid issuer tenant batch'; END IF;
          RETURN QUERY SELECT t.id FROM platform.tenants t WHERE p_after IS NULL OR t.id>p_after ORDER BY t.id LIMIT p_limit;
        END $f$;
        CREATE FUNCTION platform.claim_issuer_preparation(t uuid)
        RETURNS TABLE(work_id uuid,claim_token bigint,installation_id uuid,actor_issuer text,actor_subject text,correlation_id uuid)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_work uuid; v_installation uuid; v_issuer text; v_subject text; v_correlation uuid;
        BEGIN
          IF t IS NULL OR current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' THEN RETURN; END IF;
          PERFORM set_config('synchronous_commit','on',true); PERFORM set_config('crm.tenant_id',t::text,true);
          SELECT w.id,i.id,a.actor_issuer,a.actor_subject,a.correlation_id INTO v_work,v_installation,v_issuer,v_subject,v_correlation
            FROM platform.installation_work w JOIN platform.installations i ON i.tenant_id=w.tenant_id AND i.id=w.installation_id
            JOIN platform.installation_approvals a ON a.tenant_id=i.tenant_id AND a.installation_id=i.id AND a.approval_revision=i.active_approval_revision
            WHERE w.tenant_id=t AND i.phase='activating' AND a.approved_at>clock_timestamp()-interval '24 hours'
              AND w.issuer_prepared_revision IS DISTINCT FROM a.approval_revision
              AND ((w.state='pending' AND w.next_attempt_at<=clock_timestamp()) OR (w.state='leased' AND w.lease_until<=clock_timestamp()))
            ORDER BY w.next_attempt_at,w.id FOR UPDATE OF i,w SKIP LOCKED LIMIT 1;
          IF NOT FOUND THEN RETURN; END IF;
          RETURN QUERY UPDATE platform.installation_work w SET state='leased',claim_token=w.claim_token+1,issuer_attempt=least(w.issuer_attempt+1,12),lease_until=clock_timestamp()+interval '60 seconds'
            WHERE w.tenant_id=t AND w.id=v_work RETURNING w.id,w.claim_token,v_installation,v_issuer,v_subject,v_correlation;
        END $f$;
        CREATE FUNCTION platform.finish_issuer_preparation(t uuid,installation uuid,work uuid,token bigint,iss text,sub text,p_audiences text[])
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE c record;
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR current_setting('fsync')<>'on' OR current_setting('full_page_writes')<>'on' OR
             p_audiences IS NULL OR array_position(p_audiences,NULL) IS NOT NULL OR cardinality(p_audiences)>128 OR
             (SELECT count(DISTINCT a) FROM unnest(p_audiences) a)<>cardinality(p_audiences) THEN RETURN false; END IF;
          SELECT * INTO c FROM platform.get_installation_credential_intent(t,installation,work,token,iss,sub);
          IF NOT FOUND OR c.state<>'stored' OR c.vault_version<>1 THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true); PERFORM set_config('crm.tenant_id',t::text,true);
          IF EXISTS(SELECT FROM unnest(p_audiences) a WHERE NOT EXISTS(SELECT FROM platform.installation_issuer_provision_intents x
             WHERE x.tenant_id=t AND x.installation_id=installation AND x.work_id=work AND x.generation_id=c.generation_id AND x.approval_revision=c.approval_revision
               AND x.challenge_operation_id=c.operation_id AND x.audience=a AND x.state='client_disabled' AND x.retirement_state='pending')) THEN RETURN false; END IF;
          UPDATE platform.installation_work w SET issuer_prepared_revision=c.approval_revision,issuer_attempt=0,state='pending',lease_until=NULL,next_attempt_at=clock_timestamp()
            WHERE w.tenant_id=t AND w.id=work AND w.installation_id=installation AND w.state='leased' AND w.claim_token=token AND w.lease_until>clock_timestamp();
          RETURN FOUND;
        END $f$;
        CREATE FUNCTION platform.release_issuer_preparation(t uuid,work uuid,token bigint)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF current_setting('transaction_isolation')<>'read committed' OR t IS NULL OR work IS NULL OR token IS NULL THEN RETURN false; END IF;
          PERFORM set_config('synchronous_commit','on',true); PERFORM set_config('crm.tenant_id',t::text,true);
          UPDATE platform.installation_work w SET state='pending',lease_until=NULL,next_attempt_at=clock_timestamp()+interval '30 seconds'
            WHERE w.tenant_id=t AND w.id=work AND w.state='leased' AND w.claim_token=token AND w.lease_until>clock_timestamp();
          RETURN FOUND;
        END $f$;
        REVOKE ALL ON FUNCTION platform.list_issuer_preparation_tenants(uuid,integer),platform.claim_issuer_preparation(uuid),
          platform.finish_issuer_preparation(uuid,uuid,uuid,bigint,text,text,text[]),platform.release_issuer_preparation(uuid,uuid,bigint) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE platform.installation_work IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_work WHERE issuer_prepared_revision IS NOT NULL OR issuer_attempt<>0) THEN RAISE EXCEPTION 'issuer queue data exists; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.release_issuer_preparation(uuid,uuid,bigint);
        DROP FUNCTION platform.finish_issuer_preparation(uuid,uuid,uuid,bigint,text,text,text[]);
        DROP FUNCTION platform.claim_issuer_preparation(uuid);
        DROP FUNCTION platform.list_issuer_preparation_tenants(uuid,integer);
        ALTER TABLE platform.installation_work DROP COLUMN issuer_prepared_revision,DROP COLUMN issuer_attempt;
        """);
}
