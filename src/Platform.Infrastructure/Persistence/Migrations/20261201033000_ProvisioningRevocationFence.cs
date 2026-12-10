using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201033000_ProvisioningRevocationFence")]
public sealed class ProvisioningRevocationFence : Migration
{
    protected override void Up(MigrationBuilder migrations)
    {
        migrations.Sql("""
            CREATE FUNCTION integration.lock_provisioning_installation(t uuid,i uuid) RETURNS void
            LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
            DECLARE before_candidate bytea; before_approved bytea; current_row integration.installations;
                publisher record; denied boolean := false;
            BEGIN
                IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN
                    RAISE EXCEPTION 'CREDENTIAL_INELIGIBLE' USING ERRCODE='23514';
                END IF;
                SELECT candidate_hash,approved_hash INTO before_candidate,before_approved
                    FROM integration.installations WHERE tenant_id=t AND id=i;
                IF NOT FOUND THEN RETURN; END IF;
                -- The same publisher-before-installation order is used by discovery and approval.
                FOR publisher IN SELECT a.revoked FROM integration.publisher_anchors a
                    WHERE EXISTS(SELECT FROM integration.manifest_proofs p WHERE p.tenant_id=t AND p.installation_id=i
                      AND p.manifest_hash IN (before_candidate,before_approved)
                      AND (p.module_id,p.key_id,p.key_fingerprint)=(a.module_id,a.key_id,a.fingerprint))
                    ORDER BY a.module_id,a.key_id FOR SHARE OF a
                LOOP
                    denied:=denied OR publisher.revoked;
                END LOOP;
                SELECT * INTO current_row FROM integration.installations WHERE tenant_id=t AND id=i FOR SHARE;
                IF NOT FOUND OR denied OR current_row.state IN ('disabled','uninstalled')
                    OR current_row.candidate_hash IS DISTINCT FROM before_candidate OR current_row.approved_hash IS DISTINCT FROM before_approved THEN
                    RAISE EXCEPTION 'CREDENTIAL_INELIGIBLE' USING ERRCODE='23514';
                END IF;
            END $f$;
            CREATE FUNCTION integration.revocation_needs_repair(t uuid,i uuid) RETURNS boolean
            LANGUAGE sql VOLATILE SET search_path=pg_catalog AS $f$
                SELECT t=nullif(current_setting('crm.tenant_id',true),'')::uuid AND (
                    EXISTS(SELECT FROM integration.credential_bindings b WHERE b.tenant_id=t AND b.installation_id=i AND b.status<>'revoked')
                    OR EXISTS(SELECT FROM integration.installation_challenges c WHERE c.tenant_id=t AND c.installation_id=i AND c.status='pending'))
            $f$;
            REVOKE ALL ON FUNCTION integration.lock_provisioning_installation(uuid,uuid),integration.revocation_needs_repair(uuid,uuid) FROM PUBLIC;
            """);
        Install(migrations, true);
        migrations.Sql(PublisherRevocationReconciliation.Reconciler(true));
    }

    private static void Install(MigrationBuilder migrations, bool enabled)
    {
        var guard = enabled ? "PERFORM integration.lock_provisioning_installation(t,i);" : "";
        migrations.Sql($$"""
        CREATE OR REPLACE FUNCTION platform.create_secret_binding(t uuid,i uuid,d text,k text,iss text,sub text,correlation uuid)
        RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE ref uuid;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE OR
                NOT EXISTS(SELECT FROM integration.installations WHERE tenant_id=t AND id=i) THEN RETURN NULL; END IF;
            {{guard}}
            INSERT INTO integration.credential_bindings(tenant_id,installation_id,direction,key_id)
                VALUES(t,i,d,k) RETURNING reference_id INTO ref;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,iss,sub,'secret.binding.created',ref,'{}',correlation::text);
            RETURN ref;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.secret_intent(t uuid,i uuid,d text,op uuid,mac bytea,iss text,sub text,c uuid)
        RETURNS TABLE(ref uuid,state text,expected_mac bytea)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE r uuid;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE OR NOT EXISTS
                (SELECT FROM integration.installations WHERE tenant_id=t AND id=i) THEN RETURN; END IF;
            {{guard}}
            -- Serialize first attempts across instances, including attempts with inconsistent scope.
            PERFORM pg_advisory_xact_lock(hashtextextended(t::text || op::text,0));
            SELECT reference_id INTO r FROM integration.credential_bindings WHERE tenant_id=t AND operation_id=op;
            IF r IS NULL AND mac IS NOT NULL THEN
                r := platform.create_secret_binding(t,i,d,op::text,iss,sub,c);
                UPDATE integration.credential_bindings SET operation_id=op,payload_mac=mac WHERE tenant_id=t AND reference_id=r;
            END IF;
            RETURN QUERY SELECT b.reference_id,b.status,b.payload_mac FROM integration.credential_bindings b
                WHERE b.tenant_id=t AND b.installation_id=i AND b.direction=d AND b.operation_id=op AND (mac IS NULL OR b.predecessor IS NULL) FOR UPDATE;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.rotation_intent(t uuid,i uuid,d text,op uuid,mac bytea,iss text,sub text,c uuid,prior uuid)
        RETURNS TABLE(ref uuid,state text,expected_mac bytea)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE r uuid;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN; END IF;
            {{guard}}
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
        CREATE OR REPLACE FUNCTION platform.claim_secret_intent(t uuid,i uuid,r uuid,iss text,sub text,fence uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN false; END IF;
            {{guard}}
            UPDATE integration.credential_bindings SET lease_id=fence,lease_until=clock_timestamp()+interval '30 seconds'
                WHERE tenant_id=t AND installation_id=i AND reference_id=r AND operation_id IS NOT NULL
                  AND status IN ('pending','reconcile') AND (lease_until IS NULL OR lease_until<=clock_timestamp());
            RETURN FOUND;
        END $f$;
        """);
    }

    protected override void Down(MigrationBuilder migrations)
    {
        migrations.Sql("""
            LOCK TABLE integration.installations IN ACCESS EXCLUSIVE MODE;
            ALTER TABLE integration.installations NO FORCE ROW LEVEL SECURITY;
            DO $f$ BEGIN IF EXISTS(SELECT FROM integration.installations) THEN
                RAISE EXCEPTION 'retain provisioning revocation fence; use a forward fix'; END IF; END $f$;
            ALTER TABLE integration.installations FORCE ROW LEVEL SECURITY;
            """);
        Install(migrations, false);
        migrations.Sql(PublisherRevocationReconciliation.Reconciler(false));
        migrations.Sql("DROP FUNCTION integration.lock_provisioning_installation(uuid,uuid),integration.revocation_needs_repair(uuid,uuid)");
    }
}
