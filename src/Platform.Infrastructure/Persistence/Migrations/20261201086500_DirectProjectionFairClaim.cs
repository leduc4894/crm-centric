using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201086500_DirectProjectionFairClaim")]
public sealed class DirectProjectionFairClaim : Migration
{
    protected override void Up(MigrationBuilder migration)
    {
        migration.Sql("""
            ALTER TABLE integration.direct_event_projection_work
              ADD COLUMN enqueued_at timestamptz NOT NULL DEFAULT clock_timestamp();
            CREATE INDEX direct_projection_fair_claim ON integration.direct_event_projection_work
              (tenant_id,(coalesce(lease_until,enqueued_at)),inbox_id) WHERE state IN ('pending','leased');
            """);
        migration.Sql(Claim(true));
    }

    protected override void Down(MigrationBuilder migration)
    {
        migration.Sql(Claim(false));
        migration.Sql("""
            DROP INDEX integration.direct_projection_fair_claim;
            ALTER TABLE integration.direct_event_projection_work DROP COLUMN enqueued_at;
            """);
    }

    private static string Claim(bool fair) => $$"""
        CREATE OR REPLACE FUNCTION platform.claim_direct_projection(t uuid,worker text,seconds integer)
        RETURNS TABLE(inbox_id uuid,lease_token uuid) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          IF seconds IS NULL OR seconds NOT BETWEEN 1 AND 300 OR worker IS NULL OR length(worker) NOT BETWEEN 1 AND 128 THEN
            RAISE EXCEPTION 'DIRECT_LEASE_ARGUMENT_INVALID' USING ERRCODE='22023';
          END IF;
          RETURN QUERY WITH next AS (
            SELECT p.inbox_id FROM integration.direct_event_projection_work p WHERE p.tenant_id=t
              AND (p.state='pending' OR (p.state='leased' AND p.lease_until<=clock_timestamp()))
              ORDER BY {{(fair ? "coalesce(p.lease_until,p.enqueued_at),p.inbox_id" : "p.inbox_id")}} LIMIT 1 FOR UPDATE SKIP LOCKED
          )
          UPDATE integration.direct_event_projection_work p SET state='leased',lease_token=gen_random_uuid(),
            lease_until=clock_timestamp()+make_interval(secs=>seconds)
            FROM next WHERE p.tenant_id=t AND p.inbox_id=next.inbox_id RETURNING p.inbox_id,p.lease_token;
        END $f$;
        """;
}
