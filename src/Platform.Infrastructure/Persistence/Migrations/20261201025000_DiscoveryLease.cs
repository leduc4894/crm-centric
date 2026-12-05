using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201025000_DiscoveryLease")]
public sealed class DiscoveryLease : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        ALTER TABLE integration.discovery_work
            ADD COLUMN attempts integer NOT NULL DEFAULT 0 CHECK(attempts BETWEEN 0 AND 5),
            ADD COLUMN deadline timestamptz,
            ADD COLUMN lease_id uuid,
            ADD COLUMN lease_until timestamptz;
        CREATE FUNCTION platform.claim_install_discovery(t uuid)
        RETURNS TABLE(installation_id uuid,revision bigint,manifest_url text,lease_id uuid,remaining interval)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE job record; clock_now timestamptz := clock_timestamp();
        BEGIN
            IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RETURN; END IF;
            SELECT i.id,i.revision,r.manifest_url,w.attempts,w.deadline INTO job
                FROM integration.installations i JOIN integration.install_requests r
                ON (r.tenant_id,r.installation_id)=(i.tenant_id,i.id)
                JOIN integration.discovery_work w ON (w.tenant_id,w.installation_id)=(i.tenant_id,i.id)
                WHERE i.tenant_id=t AND i.state='discovered' AND w.status='pending'
                    AND (w.lease_until IS NULL OR w.lease_until<=clock_now)
                ORDER BY r.submitted_at,i.id LIMIT 1 FOR UPDATE OF i,w SKIP LOCKED;
            IF NOT FOUND THEN RETURN; END IF;
            IF job.attempts>=5 OR job.deadline<=clock_now THEN
                PERFORM platform.fail_install_discovery(t,job.id,job.revision,'DISCOVERY_RETRIES_EXHAUSTED',gen_random_uuid()::text);
                RETURN;
            END IF;
            installation_id := job.id; revision := job.revision; manifest_url := job.manifest_url;
            lease_id := gen_random_uuid();
            UPDATE integration.discovery_work w SET attempts=w.attempts+1,
                deadline=coalesce(w.deadline,clock_now+interval '15 minutes'),
                lease_until=least(coalesce(w.deadline,clock_now+interval '15 minutes'),clock_now+interval '1 minute'),
                lease_id=claim_install_discovery.lease_id
                WHERE w.tenant_id=t AND w.installation_id=job.id AND w.attempts=job.attempts
                    AND w.status='pending' AND (w.lease_until IS NULL OR w.lease_until<=clock_now);
            IF NOT FOUND THEN RETURN; END IF;
            remaining := least(coalesce(job.deadline,clock_now+interval '15 minutes'),clock_now+interval '1 minute')-clock_timestamp();
            RETURN NEXT;
        END $f$;
        REVOKE ALL ON FUNCTION platform.claim_install_discovery(uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.discovery_work IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.discovery_work NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.discovery_work WHERE attempts>0) THEN
                RAISE EXCEPTION 'retain discovery attempt budget';
            END IF;
        END $f$;
        ALTER TABLE integration.discovery_work FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.claim_install_discovery(uuid);
        ALTER TABLE integration.discovery_work DROP COLUMN attempts,DROP COLUMN deadline,DROP COLUMN lease_id,DROP COLUMN lease_until;
        """);
}
