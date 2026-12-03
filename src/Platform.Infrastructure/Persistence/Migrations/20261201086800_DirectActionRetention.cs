using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201086800_DirectActionRetention")]
public sealed class DirectActionRetention : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        ALTER TABLE integration.direct_action_outbox
          ADD COLUMN purge_after timestamptz,
          ADD COLUMN retention_hold boolean NOT NULL DEFAULT false,
          ADD COLUMN replay_pending boolean NOT NULL DEFAULT false;
        CREATE FUNCTION platform.purge_direct_action_payload(t uuid, action uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE work integration.direct_action_outbox%ROWTYPE;
        BEGIN
          IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RAISE insufficient_privilege; END IF;
          SELECT * INTO work FROM integration.direct_action_outbox a WHERE (a.tenant_id,a.id)=(t,action) FOR UPDATE;
          IF NOT FOUND THEN RETURN 'not_found'; END IF;
          IF work.ciphertext IS NULL THEN RETURN 'already_purged'; END IF;
          IF work.state NOT IN ('succeeded','terminal_failed') OR work.purge_after IS NULL OR work.purge_after>clock_timestamp() OR work.retention_hold OR work.replay_pending THEN RETURN 'blocked'; END IF;
          UPDATE integration.direct_action_outbox a SET ciphertext=NULL WHERE (a.tenant_id,a.id)=(t,action);
          RETURN 'purged';
        END $f$;
        REVOKE ALL ON FUNCTION platform.purge_direct_action_payload(uuid,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_action_outbox IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_action_outbox NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS (SELECT FROM integration.direct_action_outbox) THEN RAISE EXCEPTION 'DIRECT_ACTION_OUTBOX_ROLLBACK_UNSAFE'; END IF;
        END $f$;
        ALTER TABLE integration.direct_action_outbox FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.purge_direct_action_payload(uuid,uuid);
        ALTER TABLE integration.direct_action_outbox DROP COLUMN replay_pending, DROP COLUMN retention_hold, DROP COLUMN purge_after;
        """);
}
