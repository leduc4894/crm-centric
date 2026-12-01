using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201012000_CredentialLifecycle")]
public sealed class CredentialLifecycle : Migration
{
    private const string PriorActions = "'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','secret.binding.created','secret.binding.activated','secret.binding.pending','secret.binding.reconcile'";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        ALTER TABLE integration.credential_bindings ADD COLUMN predecessor uuid,
            ADD COLUMN expires_at timestamptz, ADD COLUMN revoked_at timestamptz,
            ADD COLUMN reconciled_at timestamptz,
            DROP CONSTRAINT credential_bindings_status_check,
            ADD CHECK(status IN ('pending','active','reconcile','revoked','quarantined')),
            ADD UNIQUE(tenant_id,reference_id), ADD FOREIGN KEY(tenant_id,predecessor)
                REFERENCES integration.credential_bindings(tenant_id,reference_id);
        CREATE UNIQUE INDEX one_credential_successor ON integration.credential_bindings(predecessor)
            WHERE predecessor IS NOT NULL AND status<>'revoked';
        CREATE TABLE integration.credential_work_holds(
            tenant_id uuid NOT NULL, reference_id uuid NOT NULL, work_id uuid NOT NULL,
            PRIMARY KEY(tenant_id,reference_id,work_id),
            FOREIGN KEY(tenant_id,reference_id) REFERENCES integration.credential_bindings(tenant_id,reference_id));
        ALTER TABLE integration.credential_work_holds ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.credential_work_holds FORCE ROW LEVEL SECURITY;
        CREATE POLICY hold_tenant ON integration.credential_work_holds
            USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}},'secret.binding.revoked','secret.binding.recovered','secret.binding.quarantined'));

        CREATE FUNCTION platform.rotation_intent(t uuid,i uuid,d text,op uuid,mac bytea,iss text,sub text,c uuid,prior uuid)
        RETURNS TABLE(ref uuid,state text,expected_mac bytea)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE r uuid;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN; END IF;
            PERFORM pg_advisory_xact_lock(hashtextextended(t::text || op::text,0));
            IF EXISTS(SELECT FROM integration.credential_bindings WHERE tenant_id=t AND operation_id=op) THEN
                RETURN QUERY SELECT b.reference_id,b.status,b.payload_mac FROM integration.credential_bindings b
                    WHERE b.tenant_id=t AND b.installation_id=i AND b.direction=d AND b.operation_id=op AND b.predecessor=prior;
                RETURN;
            END IF;
            PERFORM FROM integration.credential_bindings WHERE tenant_id=t AND installation_id=i AND direction=d
                AND reference_id=prior AND status='active' AND operation_id IS NOT NULL AND expires_at IS NULL
                AND revoked_at IS NULL FOR UPDATE;
            IF NOT FOUND THEN RETURN; END IF;
            SELECT s.ref INTO r FROM platform.secret_intent(t,i,d,op,mac,iss,sub,c) s;
            UPDATE integration.credential_bindings SET predecessor=prior WHERE tenant_id=t AND reference_id=r;
            RETURN QUERY SELECT b.reference_id,b.status,b.payload_mac FROM integration.credential_bindings b
                WHERE b.tenant_id=t AND b.reference_id=r;
        END $f$;

        CREATE FUNCTION integration.guard_credential_transition() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            IF OLD.revoked_at IS NOT NULL OR NEW.status='revoked' THEN
                NEW.status := 'revoked';
                NEW.revoked_at := coalesce(OLD.revoked_at,clock_timestamp());
            ELSIF NEW.status='active' AND OLD.status<>'active' THEN
                IF OLD.status='quarantined' THEN RAISE EXCEPTION 'credential quarantined' USING ERRCODE='23514'; END IF;
                IF NEW.predecessor IS NOT NULL THEN
                    UPDATE integration.credential_bindings SET expires_at=clock_timestamp()+
                        CASE NEW.direction WHEN 'inbound' THEN interval '24 hours' ELSE interval '0' END
                        WHERE tenant_id=NEW.tenant_id AND installation_id=NEW.installation_id AND direction=NEW.direction
                            AND reference_id=NEW.predecessor AND status='active' AND revoked_at IS NULL
                            AND expires_at IS NULL;
                    IF NOT FOUND THEN RAISE EXCEPTION 'rotation predecessor unavailable' USING ERRCODE='23514'; END IF;
                END IF;
            END IF;
            RETURN NEW;
        END $f$;
        CREATE TRIGGER guard_credential_transition BEFORE UPDATE ON integration.credential_bindings
            FOR EACH ROW EXECUTE FUNCTION integration.guard_credential_transition();

        CREATE FUNCTION platform.manage_secret(t uuid,i uuid,r uuid,iss text,sub text,revoke_key boolean,c uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE b integration.credential_bindings;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN NULL; END IF;
            SELECT * INTO b FROM integration.credential_bindings WHERE tenant_id=t AND installation_id=i AND reference_id=r FOR UPDATE;
            IF NOT FOUND THEN RETURN NULL; END IF;
            IF revoke_key THEN
                IF b.status<>'revoked' THEN
                    UPDATE integration.credential_bindings SET status='revoked',lease_id=NULL,lease_until=NULL
                        WHERE tenant_id=t AND reference_id=r;
                    INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                        VALUES(gen_random_uuid(),t,iss,sub,'secret.binding.revoked',r,'{}',c::text);
                END IF;
                RETURN 'revoked';
            END IF;
            IF EXISTS(SELECT FROM integration.credential_work_holds WHERE tenant_id=t AND reference_id=r) THEN RETURN 'held'; END IF;
            IF b.reconciled_at IS NULL OR b.status<>'revoked' OR b.revoked_at IS NULL THEN RETURN 'ineligible'; END IF;
            RETURN 'eligible';
        END $f$;
        -- Operator attests to newer revocation evidence after reconciling isolated stores and fenced workers.
        -- An unknown or unconfirmed outcome can only close the binding.
        CREATE FUNCTION platform.recover_secret(t uuid,i uuid,r uuid,confirmed_revoked boolean,c uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY INVOKER SET search_path=pg_catalog AS $f$
        BEGIN
            IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid OR c IS NULL THEN RETURN false; END IF;
            UPDATE integration.credential_bindings SET status=CASE WHEN confirmed_revoked IS TRUE THEN 'revoked' ELSE 'quarantined' END,
                reconciled_at=CASE WHEN confirmed_revoked IS TRUE THEN clock_timestamp() END,lease_id=NULL,lease_until=NULL
                WHERE tenant_id=t AND installation_id=i AND reference_id=r;
            IF NOT FOUND THEN RETURN false; END IF;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,'database-operator',session_user,
                    CASE WHEN confirmed_revoked IS TRUE THEN 'secret.binding.recovered' ELSE 'secret.binding.quarantined' END,r,'{}',c::text);
            RETURN true;
        END $f$;
        CREATE FUNCTION platform.eligible_secret(t uuid,i uuid,r uuid,iss text,sub text)
        RETURNS TABLE(direction text,operation_id uuid,payload_mac bytea)
        LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT b.direction,b.operation_id,b.payload_mac FROM integration.credential_bindings b
            WHERE platform.binding_manager(t,iss,sub) AND b.tenant_id=t AND b.installation_id=i AND b.reference_id=r
                AND b.status='active' AND b.operation_id IS NOT NULL AND b.revoked_at IS NULL
                AND (b.expires_at IS NULL OR b.expires_at>clock_timestamp()) FOR SHARE
        $f$;
        REVOKE ALL ON FUNCTION platform.rotation_intent(uuid,uuid,text,uuid,bytea,text,text,uuid,uuid),
            platform.manage_secret(uuid,uuid,uuid,text,text,boolean,uuid),platform.eligible_secret(uuid,uuid,uuid,text,text),
            integration.guard_credential_transition(),platform.recover_secret(uuid,uuid,uuid,boolean,uuid) FROM PUBLIC;
        {{InboundLookup(true)}}
        """);

    private static string InboundLookup(bool lifecycle) => $$"""
        CREATE OR REPLACE FUNCTION platform.inbound_binding(i uuid,k text) RETURNS TABLE(tenant_id uuid,reference_id uuid,status text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE previous_installation text := current_setting('crm.lookup_installation',true);
                previous_key text := current_setting('crm.lookup_key',true);
        BEGIN
            PERFORM set_config('crm.lookup_installation',i::text,true),set_config('crm.lookup_key',k,true);
            RETURN QUERY SELECT b.tenant_id,b.reference_id,{{(lifecycle ? "CASE WHEN b.revoked_at IS NOT NULL OR b.expires_at<=clock_timestamp() THEN 'revoked' ELSE b.status END" : "b.status")}}
                FROM integration.credential_bindings b WHERE b.installation_id=i AND b.key_id=k AND b.direction='inbound';
            PERFORM set_config('crm.lookup_installation',coalesce(previous_installation,''),true),
                set_config('crm.lookup_key',coalesce(previous_key,''),true);
        END $f$;
        """;

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        LOCK TABLE integration.credential_bindings IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.credential_bindings NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.credential_bindings) THEN RAISE EXCEPTION 'credential bindings exist; use a forward fix'; END IF;
        END $f$;
        ALTER TABLE integration.credential_bindings FORCE ROW LEVEL SECURITY;
        {{InboundLookup(false)}}
        DROP FUNCTION platform.rotation_intent(uuid,uuid,text,uuid,bytea,text,text,uuid,uuid),
            platform.manage_secret(uuid,uuid,uuid,text,text,boolean,uuid),platform.eligible_secret(uuid,uuid,uuid,text,text);
        DROP TRIGGER guard_credential_transition ON integration.credential_bindings;
        DROP FUNCTION integration.guard_credential_transition(),platform.recover_secret(uuid,uuid,uuid,boolean,uuid);
        DROP TABLE integration.credential_work_holds;
        ALTER TABLE integration.credential_bindings DROP COLUMN predecessor,DROP COLUMN expires_at,DROP COLUMN revoked_at,
            DROP COLUMN reconciled_at,DROP CONSTRAINT credential_bindings_status_check,
            ADD CHECK(status IN ('pending','active','reconcile','revoked')),DROP CONSTRAINT credential_bindings_tenant_id_reference_id_key;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}}));
        """);
}
