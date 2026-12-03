using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201072000_DirectSubscriptionRevisionFence")]
public sealed class DirectSubscriptionRevisionFence : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        -- Backfill while connection creation and subscription writers are blocked.
        LOCK TABLE integration.direct_connections, integration.direct_event_subscription_revision,
          integration.direct_event_subscriptions IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_connections NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_event_subscription_revision NO FORCE ROW LEVEL SECURITY;
        INSERT INTO integration.direct_event_subscription_revision(tenant_id,connection_id,revision)
          SELECT d.tenant_id,d.id,1 FROM integration.direct_connections d
          ON CONFLICT (tenant_id,connection_id) DO NOTHING;
        ALTER TABLE integration.direct_event_subscription_revision FORCE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_connections FORCE ROW LEVEL SECURITY;

        CREATE FUNCTION integration.direct_subscription_revision_on_connection() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          INSERT INTO integration.direct_event_subscription_revision(tenant_id,connection_id,revision)
            VALUES(NEW.tenant_id,NEW.id,1);
          RETURN NEW;
        END $f$;
        CREATE TRIGGER direct_subscription_revision_on_connection AFTER INSERT ON integration.direct_connections
          FOR EACH ROW EXECUTE FUNCTION integration.direct_subscription_revision_on_connection();

        CREATE FUNCTION integration.guard_direct_subscription_revision() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          IF TG_OP='UPDATE' AND pg_trigger_depth()=2
            AND (NEW.tenant_id,NEW.connection_id)=(OLD.tenant_id,OLD.connection_id)
            AND NEW.revision=OLD.revision+1 THEN RETURN NEW; END IF;
          RAISE EXCEPTION 'DIRECT_SUBSCRIPTION_REVISION_IMMUTABLE' USING ERRCODE='23514';
        END $f$;
        CREATE TRIGGER guard_direct_subscription_revision_row BEFORE UPDATE OR DELETE
          ON integration.direct_event_subscription_revision FOR EACH ROW
          EXECUTE FUNCTION integration.guard_direct_subscription_revision();
        CREATE TRIGGER guard_direct_subscription_revision_truncate BEFORE TRUNCATE
          ON integration.direct_event_subscription_revision FOR EACH STATEMENT
          EXECUTE FUNCTION integration.guard_direct_subscription_revision();

        CREATE FUNCTION integration.fence_direct_subscription_change() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE t uuid; conn uuid;
        BEGIN
          IF TG_OP='DELETE' THEN t:=OLD.tenant_id; conn:=OLD.connection_id;
          ELSE t:=NEW.tenant_id; conn:=NEW.connection_id; END IF;
          IF TG_OP='UPDATE' AND (OLD.tenant_id,OLD.connection_id) IS DISTINCT FROM (NEW.tenant_id,NEW.connection_id) THEN
            RAISE EXCEPTION 'DIRECT_SUBSCRIPTION_SCOPE_IMMUTABLE' USING ERRCODE='23514';
          END IF;
          -- Match admission lock order to avoid accepting a mixed revision.
          PERFORM 1 FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          IF NOT FOUND THEN RAISE EXCEPTION 'DIRECT_SUBSCRIPTION_CONNECTION_MISSING' USING ERRCODE='23503'; END IF;
          UPDATE integration.direct_event_subscription_revision r SET revision=r.revision+1
            WHERE (r.tenant_id,r.connection_id)=(t,conn);
          IF NOT FOUND THEN RAISE EXCEPTION 'DIRECT_SUBSCRIPTION_REVISION_MISSING' USING ERRCODE='23503'; END IF;
          IF TG_OP='DELETE' THEN RETURN OLD; END IF;
          RETURN NEW;
        END $f$;
        CREATE TRIGGER fence_direct_subscription_change BEFORE INSERT OR UPDATE OR DELETE
          ON integration.direct_event_subscriptions FOR EACH ROW
          EXECUTE FUNCTION integration.fence_direct_subscription_change();
        CREATE FUNCTION integration.reject_direct_subscription_truncate() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN RAISE EXCEPTION 'DIRECT_SUBSCRIPTION_TRUNCATE_UNSAFE' USING ERRCODE='23514'; END $f$;
        CREATE TRIGGER reject_direct_subscription_truncate BEFORE TRUNCATE ON integration.direct_event_subscriptions
          FOR EACH STATEMENT EXECUTE FUNCTION integration.reject_direct_subscription_truncate();
        REVOKE ALL ON FUNCTION integration.direct_subscription_revision_on_connection(),
          integration.guard_direct_subscription_revision(),integration.fence_direct_subscription_change(),
          integration.reject_direct_subscription_truncate() FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_event_subscription_revision IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_event_subscription_revision NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
          IF EXISTS(SELECT FROM integration.direct_event_subscription_revision) THEN
            RAISE EXCEPTION 'DIRECT_SUBSCRIPTION_REVISION_ROLLBACK_UNSAFE';
          END IF;
        END $f$;
        DROP TRIGGER reject_direct_subscription_truncate ON integration.direct_event_subscriptions;
        DROP TRIGGER fence_direct_subscription_change ON integration.direct_event_subscriptions;
        DROP TRIGGER guard_direct_subscription_revision_row ON integration.direct_event_subscription_revision;
        DROP TRIGGER guard_direct_subscription_revision_truncate ON integration.direct_event_subscription_revision;
        DROP TRIGGER direct_subscription_revision_on_connection ON integration.direct_connections;
        DROP FUNCTION integration.reject_direct_subscription_truncate(),integration.fence_direct_subscription_change(),
          integration.guard_direct_subscription_revision(),integration.direct_subscription_revision_on_connection();
        ALTER TABLE integration.direct_event_subscription_revision FORCE ROW LEVEL SECURITY;
        """);
}
