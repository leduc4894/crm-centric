using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128060000_InstallationWorkFailures")]
public sealed class InstallationWorkFailures : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE platform.installations ADD COLUMN failure_reason text;
        ALTER TABLE platform.installations ADD COLUMN failure_retryable boolean;
        ALTER TABLE platform.installations ADD CONSTRAINT installation_failure_shape CHECK
            ((failure_reason IS NULL AND failure_retryable IS NULL) OR
             (failure_reason IS NOT NULL AND failure_reason IN ('INSTALL_FETCH_TIMEOUT','INSTALL_FETCH_TRANSPORT','INSTALL_MANIFEST_INVALID','INSTALL_SIGNATURE_INVALID','INSTALL_RETRY_EXHAUSTED') AND failure_retryable IS NOT NULL AND phase='failed'));
        CREATE FUNCTION platform.fail_installation_work(p_tenant uuid,p_work uuid,p_token bigint,p_reason text)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_installation uuid; v_attempt integer; v_created timestamptz; v_transient boolean;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'installation failure requires read committed isolation'; END IF;
          IF p_tenant IS NULL OR p_work IS NULL OR p_token IS NULL OR p_reason IS NULL OR
              p_reason NOT IN ('INSTALL_FETCH_TIMEOUT','INSTALL_FETCH_TRANSPORT','INSTALL_MANIFEST_INVALID','INSTALL_SIGNATURE_INVALID') THEN RETURN false; END IF;
          v_transient := p_reason IN ('INSTALL_FETCH_TIMEOUT','INSTALL_FETCH_TRANSPORT');
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT i.id,i.created_at INTO v_installation,v_created
            FROM platform.installations i JOIN platform.installation_work w ON w.tenant_id=i.tenant_id AND w.installation_id=i.id
           WHERE w.tenant_id=p_tenant AND w.id=p_work AND i.phase='pending_manifest' FOR UPDATE OF i;
          IF NOT FOUND THEN RETURN false; END IF;
          SELECT w.attempt INTO v_attempt FROM platform.installation_work w
           WHERE w.tenant_id=p_tenant AND w.id=p_work AND w.state='leased' AND w.claim_token=p_token
             AND w.lease_until > clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          IF v_transient AND v_attempt < 12 AND v_created > clock_timestamp()-interval '24 hours' THEN
            UPDATE platform.installation_work SET state='pending',lease_until=NULL,
              next_attempt_at=clock_timestamp() + (random() * LEAST(power(2::numeric,v_attempt-1),900)::double precision) * interval '1 second'
             WHERE tenant_id=p_tenant AND id=p_work;
          ELSE
            UPDATE platform.installation_work SET state='failed',lease_until=NULL WHERE tenant_id=p_tenant AND id=p_work;
            UPDATE platform.installations SET phase='failed',revision=revision+1,failure_reason=p_reason,failure_retryable=v_transient
              WHERE tenant_id=p_tenant AND id=v_installation;
          END IF;
          RETURN true;
        END $f$;
        CREATE FUNCTION platform.expire_installation_work(p_tenant uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_installation uuid; v_work uuid;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'installation expiration requires read committed isolation'; END IF;
          IF p_tenant IS NULL THEN RETURN false; END IF;
          PERFORM set_config('crm.tenant_id',p_tenant::text,true);
          SELECT i.id,w.id INTO v_installation,v_work FROM platform.installations i JOIN platform.installation_work w
            ON w.tenant_id=i.tenant_id AND w.installation_id=i.id
           WHERE i.tenant_id=p_tenant AND i.phase='pending_manifest'
             AND (w.attempt >= 12 OR i.created_at <= clock_timestamp()-interval '24 hours')
             AND (w.state='pending' OR (w.state='leased' AND w.lease_until <= clock_timestamp()))
           ORDER BY w.next_attempt_at,w.id FOR UPDATE OF i SKIP LOCKED LIMIT 1;
          IF NOT FOUND THEN RETURN false; END IF;
          UPDATE platform.installation_work w SET state='failed',lease_until=NULL
           WHERE w.tenant_id=p_tenant AND w.id=v_work
             AND (w.state='pending' OR (w.state='leased' AND w.lease_until <= clock_timestamp()));
          IF NOT FOUND THEN RETURN false; END IF;
          UPDATE platform.installations SET phase='failed',revision=revision+1,
             failure_reason='INSTALL_RETRY_EXHAUSTED',failure_retryable=true
           WHERE tenant_id=p_tenant AND id=v_installation;
          RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION platform.fail_installation_work(uuid,uuid,bigint,text) FROM PUBLIC;
        REVOKE ALL ON FUNCTION platform.expire_installation_work(uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $body$ BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'installation failure downgrade requires read committed isolation'; END IF;
        END $body$;
        LOCK TABLE platform.installations,platform.installation_work IN ACCESS EXCLUSIVE MODE;
        DO $body$ DECLARE tenant_row record; BEGIN
          FOR tenant_row IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',tenant_row.id::text,true);
            IF EXISTS(SELECT FROM platform.installations WHERE failure_reason IS NOT NULL) OR
               EXISTS(SELECT FROM platform.installation_work WHERE state='leased') THEN
              RAISE EXCEPTION 'installation failure or lease exists; use a forward fix';
            END IF;
          END LOOP;
        END $body$;
        DROP FUNCTION platform.expire_installation_work(uuid);
        DROP FUNCTION platform.fail_installation_work(uuid,uuid,bigint,text);
        ALTER TABLE platform.installations DROP CONSTRAINT installation_failure_shape;
        ALTER TABLE platform.installations DROP COLUMN failure_retryable;
        ALTER TABLE platform.installations DROP COLUMN failure_reason;
        """);
}
