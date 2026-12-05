using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201082000_DirectConnectionRetirement")]
public sealed class DirectConnectionRetirement : Migration
{
    internal const string PriorActions = InitialChallengeDelivery.PriorActions +
        ",'installation.activated','installation.challenge_restarted','installation.disabled','installation.rotation_requested','installation.reapproval_requested','connection.created','connection.credential_reserved','connection.credential_published','connection.credential_failed','connection.credential_retry_required','connection.credential_revoked','connection.event_catalog_created','connection.activated','connection.disabled','connection.action_catalog_created'";

    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        REVOKE ALL ON FUNCTION platform.protect_direct_inbox_dedup_authority() FROM PUBLIC;
        ALTER TABLE integration.direct_connections ADD COLUMN retired_at timestamptz;
        ALTER TABLE integration.direct_connections ADD CONSTRAINT direct_connection_retired_disabled CHECK(retired_at IS NULL OR state='disabled');
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}},'connection.retired'));
        CREATE FUNCTION integration.guard_retired_connection() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
          IF OLD.retired_at IS NOT NULL AND (TG_OP='DELETE' OR NEW IS DISTINCT FROM OLD) THEN
            RAISE EXCEPTION 'DIRECT_CONNECTION_RETIRED' USING ERRCODE='23514';
          END IF;
          IF TG_OP='DELETE' THEN RETURN OLD; END IF; RETURN NEW;
        END $f$;
        CREATE TRIGGER guard_retired_connection BEFORE UPDATE OR DELETE ON integration.direct_connections
          FOR EACH ROW EXECUTE FUNCTION integration.guard_retired_connection();
        CREATE FUNCTION integration.guard_retired_configuration() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE t uuid; c uuid; retired timestamptz;
        BEGIN
          IF TG_OP='DELETE' THEN t:=OLD.tenant_id; c:=OLD.connection_id; ELSE t:=NEW.tenant_id; c:=NEW.connection_id; END IF;
          IF TG_OP='UPDATE' AND (NEW.tenant_id,NEW.connection_id) IS DISTINCT FROM (OLD.tenant_id,OLD.connection_id) THEN
            RAISE EXCEPTION 'DIRECT_CONNECTION_SCOPE_IMMUTABLE' USING ERRCODE='23514'; END IF;
          SELECT d.retired_at INTO retired FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,c) FOR UPDATE;
          IF NOT FOUND OR retired IS NOT NULL THEN RAISE EXCEPTION 'DIRECT_CONNECTION_RETIRED' USING ERRCODE='23514'; END IF;
          IF TG_OP='DELETE' THEN RETURN OLD; END IF; RETURN NEW;
        END $f$;
        CREATE TRIGGER guard_retired_event_catalog BEFORE INSERT OR UPDATE OR DELETE ON integration.direct_event_catalog FOR EACH ROW EXECUTE FUNCTION integration.guard_retired_configuration();
        CREATE TRIGGER guard_retired_action_catalog BEFORE INSERT OR UPDATE OR DELETE ON integration.direct_action_catalog FOR EACH ROW EXECUTE FUNCTION integration.guard_retired_configuration();
        CREATE TRIGGER guard_retired_credential_operation BEFORE INSERT OR UPDATE OR DELETE ON integration.direct_credential_operations FOR EACH ROW EXECUTE FUNCTION integration.guard_retired_configuration();
        CREATE TRIGGER guard_retired_credential_binding BEFORE INSERT OR UPDATE OR DELETE ON integration.direct_credential_bindings FOR EACH ROW EXECUTE FUNCTION integration.guard_retired_configuration();
        CREATE TRIGGER guard_retired_subscription BEFORE INSERT OR UPDATE OR DELETE ON integration.direct_event_subscriptions FOR EACH ROW EXECUTE FUNCTION integration.guard_retired_configuration();
        CREATE OR REPLACE FUNCTION integration.direct_event_work_payload_guard() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE payload text; c uuid; retired timestamptz;
        BEGIN
          SELECT i.connection_id INTO c FROM integration.direct_event_inbox i WHERE (i.tenant_id,i.id)=(NEW.tenant_id,NEW.inbox_id);
          IF NOT FOUND THEN RAISE EXCEPTION 'EVENT_PAYLOAD_EXPIRED'; END IF;
          SELECT d.retired_at INTO retired FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(NEW.tenant_id,c) FOR UPDATE;
          IF NOT FOUND OR retired IS NOT NULL THEN RAISE EXCEPTION 'DIRECT_CONNECTION_RETIRED' USING ERRCODE='23514'; END IF;
          SELECT i.ciphertext INTO payload FROM integration.direct_event_inbox i WHERE (i.tenant_id,i.id)=(NEW.tenant_id,NEW.inbox_id) FOR UPDATE;
          IF NOT FOUND OR payload IS NULL THEN RAISE EXCEPTION 'EVENT_PAYLOAD_EXPIRED'; END IF;
          RETURN NEW;
        END $f$;
        CREATE FUNCTION platform.read_direct_connection_retirement(t uuid,conn uuid,iss text,sub text)
        RETURNS TABLE(retired_at timestamptz,version bigint) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
          IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid OR NOT platform.lock_active_membership(iss,sub,t) OR NOT platform.lock_verified_staff(iss,sub) THEN RAISE insufficient_privilege; END IF;
          RETURN QUERY SELECT d.retired_at,d.version FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn);
        END $f$;
        CREATE FUNCTION platform.retire_direct_connection(t uuid,conn uuid,expected bigint,iss text,sub text,correlation text)
        RETURNS TABLE(status text,retired_at timestamptz,version bigint) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE d integration.direct_connections%ROWTYPE;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          IF current_setting('transaction_isolation')<>'read committed' OR expected IS NULL OR expected<1 OR correlation IS NULL OR length(correlation)=0 THEN RAISE EXCEPTION 'DIRECT_RETIREMENT_ARGUMENT_INVALID' USING ERRCODE='22023'; END IF;
          SELECT * INTO d FROM integration.direct_connections c WHERE (c.tenant_id,c.id)=(t,conn) FOR UPDATE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::timestamptz,NULL::bigint; RETURN; END IF;
          IF d.version<>expected THEN RETURN QUERY SELECT 'stale'::text,NULL::timestamptz,NULL::bigint; RETURN; END IF;
          IF d.retired_at IS NOT NULL THEN RETURN QUERY SELECT 'retired'::text,d.retired_at,d.version; RETURN; END IF;
          PERFORM pg_advisory_xact_lock(hashtextextended(t::text||':'||conn::text,429112));
          IF EXISTS (SELECT FROM integration.direct_credential_operations o WHERE (o.tenant_id,o.connection_id)=(t,conn) AND (o.state IN ('reserved','retry_required') OR (o.state='published' AND NOT EXISTS (SELECT FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.reference_id,b.status)=(t,conn,o.id,'active'))))) THEN
            RETURN QUERY SELECT 'cleanup_pending'::text,NULL::timestamptz,NULL::bigint; RETURN;
          END IF;
          IF EXISTS (SELECT FROM integration.direct_event_work w JOIN integration.direct_event_inbox i ON (i.tenant_id,i.id)=(w.tenant_id,w.inbox_id) WHERE (i.tenant_id,i.connection_id)=(t,conn) AND w.state IN ('pending','leased')) THEN
            RETURN QUERY SELECT 'work_pending'::text,NULL::timestamptz,NULL::bigint; RETURN;
          END IF;
          UPDATE integration.direct_credential_bindings b SET status='revoked' WHERE (b.tenant_id,b.connection_id,b.status)=(t,conn,'active');
          UPDATE integration.direct_connections c SET state='disabled',retired_at=clock_timestamp(),version=c.version+1 WHERE (c.tenant_id,c.id)=(t,conn) RETURNING c.* INTO d;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id) VALUES(gen_random_uuid(),t,iss,sub,'connection.retired',conn,'Connection permanently retired',correlation);
          RETURN QUERY SELECT 'retired'::text,d.retired_at,d.version;
        END $f$;
        REVOKE ALL ON FUNCTION integration.guard_retired_connection(),integration.guard_retired_configuration(),platform.read_direct_connection_retirement(uuid,uuid,text,text),platform.retire_direct_connection(uuid,uuid,bigint,text,text,text) FROM PUBLIC;
        CREATE OR REPLACE FUNCTION platform.transition_direct_connection(t uuid,conn uuid,expected bigint,requested text,iss text,sub text,correlation text)
        RETURNS TABLE(status text,name text,base_url text,state text,version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE current_row integration.direct_connections%ROWTYPE;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          IF expected IS NULL OR expected<1 OR requested NOT IN ('active','disabled') OR correlation IS NULL OR length(correlation)=0 THEN
            RAISE EXCEPTION 'DIRECT_CONNECTION_TRANSITION_INVALID' USING ERRCODE='22023';
          END IF;
          SELECT * INTO current_row FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN; END IF;
          IF current_row.version<>expected THEN RETURN QUERY SELECT 'stale'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN; END IF;
          IF current_row.retired_at IS NOT NULL THEN RETURN QUERY SELECT 'conflict'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN; END IF;
          IF requested='disabled' THEN
            PERFORM pg_advisory_xact_lock(hashtextextended(t::text||':'||conn::text,429112));
          END IF;
          IF current_row.state=requested OR (requested='disabled' AND current_row.state<>'active') THEN
            RETURN QUERY SELECT 'conflict'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN;
          END IF;
          IF requested='active' AND (NOT ((EXISTS (SELECT FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.slot,b.status)=(t,conn,'inbound-hmac','active'))
                    AND EXISTS (SELECT FROM integration.direct_event_catalog e WHERE (e.tenant_id,e.connection_id,e.active)=(t,conn,true)))
                   OR (EXISTS (SELECT FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.slot,b.status)=(t,conn,'outbound-api-key','active'))
                    AND EXISTS (SELECT FROM integration.direct_action_catalog a WHERE (a.tenant_id,a.connection_id,a.active)=(t,conn,true))))
            OR EXISTS (SELECT FROM integration.direct_credential_operations o WHERE (o.tenant_id,o.connection_id)=(t,conn) AND o.state IN ('reserved','retry_required'))) THEN
            RETURN QUERY SELECT 'incomplete'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN;
          END IF;
          UPDATE integration.direct_connections d SET state=requested,version=d.version+1 WHERE (d.tenant_id,d.id)=(t,conn) RETURNING d.* INTO current_row;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,iss,sub,CASE requested WHEN 'active' THEN 'connection.activated' ELSE 'connection.disabled' END,conn,'Connection state changed',correlation);
          RETURN QUERY SELECT 'updated'::text,current_row.name,current_row.base_url,current_row.state,current_row.version;
        END $f$;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        LOCK TABLE integration.direct_connections IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_connections NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN IF EXISTS (SELECT FROM integration.direct_connections WHERE retired_at IS NOT NULL) OR EXISTS (SELECT FROM audit.entries WHERE action='connection.retired') THEN RAISE EXCEPTION 'DIRECT_RETIREMENT_ROLLBACK_UNSAFE'; END IF; END $f$;
        ALTER TABLE integration.direct_connections FORCE ROW LEVEL SECURITY;
        DROP TRIGGER guard_retired_subscription ON integration.direct_event_subscriptions;
        DROP TRIGGER guard_retired_credential_binding ON integration.direct_credential_bindings;
        DROP TRIGGER guard_retired_credential_operation ON integration.direct_credential_operations;
        DROP TRIGGER guard_retired_action_catalog ON integration.direct_action_catalog;
        DROP TRIGGER guard_retired_event_catalog ON integration.direct_event_catalog;
        DROP TRIGGER guard_retired_connection ON integration.direct_connections;
        DROP FUNCTION integration.guard_retired_connection(),integration.guard_retired_configuration(),platform.read_direct_connection_retirement(uuid,uuid,text,text),platform.retire_direct_connection(uuid,uuid,bigint,text,text,text);
        CREATE OR REPLACE FUNCTION integration.direct_event_work_payload_guard() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE payload text;
        BEGIN
          SELECT i.ciphertext INTO payload FROM integration.direct_event_inbox i WHERE (i.tenant_id,i.id)=(NEW.tenant_id,NEW.inbox_id) FOR UPDATE;
          IF NOT FOUND OR payload IS NULL THEN RAISE EXCEPTION 'EVENT_PAYLOAD_EXPIRED'; END IF;
          RETURN NEW;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.transition_direct_connection(t uuid,conn uuid,expected bigint,requested text,iss text,sub text,correlation text)
        RETURNS TABLE(status text,name text,base_url text,state text,version bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE current_row integration.direct_connections%ROWTYPE;
        BEGIN
          PERFORM integration.check_direct_connection_admin(t,iss,sub);
          IF expected IS NULL OR expected<1 OR requested NOT IN ('active','disabled') OR correlation IS NULL OR length(correlation)=0 THEN
            RAISE EXCEPTION 'DIRECT_CONNECTION_TRANSITION_INVALID' USING ERRCODE='22023';
          END IF;
          SELECT * INTO current_row FROM integration.direct_connections d WHERE (d.tenant_id,d.id)=(t,conn) FOR UPDATE;
          IF NOT FOUND THEN RETURN QUERY SELECT 'not_found'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN; END IF;
          IF current_row.version<>expected THEN RETURN QUERY SELECT 'stale'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN; END IF;
          IF requested='disabled' THEN
            PERFORM pg_advisory_xact_lock(hashtextextended(t::text||':'||conn::text,429112));
          END IF;
          IF current_row.state=requested OR (requested='disabled' AND current_row.state<>'active') THEN
            RETURN QUERY SELECT 'conflict'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN;
          END IF;
          IF requested='active' AND (NOT ((EXISTS (SELECT FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.slot,b.status)=(t,conn,'inbound-hmac','active'))
                    AND EXISTS (SELECT FROM integration.direct_event_catalog e WHERE (e.tenant_id,e.connection_id,e.active)=(t,conn,true)))
                   OR (EXISTS (SELECT FROM integration.direct_credential_bindings b WHERE (b.tenant_id,b.connection_id,b.slot,b.status)=(t,conn,'outbound-api-key','active'))
                    AND EXISTS (SELECT FROM integration.direct_action_catalog a WHERE (a.tenant_id,a.connection_id,a.active)=(t,conn,true))))
            OR EXISTS (SELECT FROM integration.direct_credential_operations o WHERE (o.tenant_id,o.connection_id)=(t,conn) AND o.state IN ('reserved','retry_required'))) THEN
            RETURN QUERY SELECT 'incomplete'::text,NULL::text,NULL::text,NULL::text,NULL::bigint; RETURN;
          END IF;
          UPDATE integration.direct_connections d SET state=requested,version=d.version+1 WHERE (d.tenant_id,d.id)=(t,conn) RETURNING d.* INTO current_row;
          INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
            VALUES(gen_random_uuid(),t,iss,sub,CASE requested WHEN 'active' THEN 'connection.activated' ELSE 'connection.disabled' END,conn,'Connection state changed',correlation);
          RETURN QUERY SELECT 'updated'::text,current_row.name,current_row.base_url,current_row.state,current_row.version;
        END $f$;
        ALTER TABLE integration.direct_connections DROP CONSTRAINT direct_connection_retired_disabled, DROP COLUMN retired_at;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}}));
        """);
}
