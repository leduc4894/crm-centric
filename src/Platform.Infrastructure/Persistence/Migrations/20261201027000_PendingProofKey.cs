using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201027000_PendingProofKey")]
public sealed class PendingProofKey : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        ALTER TABLE integration.credential_bindings DROP CONSTRAINT credential_bindings_status_check,
            ADD CHECK(status IN ('pending','active','reconcile','revoked','quarantined','proof_ready')),
            ADD COLUMN proof_confirmed_at timestamptz, ADD COLUMN proof_confirmation_id uuid,
            ADD COLUMN proof_confirmed_by text, ADD COLUMN proof_storage_version integer,
            ADD CHECK (status <> 'proof_ready' OR (operation_id IS NOT NULL AND direction='inbound'
                AND proof_confirmed_at IS NOT NULL AND proof_confirmation_id IS NOT NULL AND proof_confirmed_by IS NOT NULL
                AND proof_storage_version IS NOT NULL AND proof_storage_version=1));
        CREATE FUNCTION platform.requires_installation_proof(t uuid,i uuid,iss text,sub text)
        RETURNS boolean LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT platform.binding_manager(t,iss,sub) AND EXISTS(SELECT FROM integration.install_requests
                WHERE tenant_id=t AND installation_id=i)
        $f$;
        REVOKE ALL ON FUNCTION platform.requires_installation_proof(uuid,uuid,text,text) FROM PUBLIC;
        CREATE FUNCTION platform.confirm_pending_proof_key(t uuid,i uuid,r uuid,op uuid,mac bytea,c uuid)
        RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE binding integration.credential_bindings;
        BEGIN
            IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid OR c IS NULL
                OR octet_length(mac) IS DISTINCT FROM 32 THEN RETURN false; END IF;
            PERFORM FROM integration.installations x JOIN integration.install_requests q
                ON (q.tenant_id,q.installation_id)=(x.tenant_id,x.id)
                WHERE x.tenant_id=t AND x.id=i AND x.state IN ('discovered','validated','pending_approval') FOR UPDATE OF x;
            IF NOT FOUND THEN RETURN false; END IF;
            SELECT * INTO binding FROM integration.credential_bindings b WHERE b.tenant_id=t AND b.installation_id=i
                AND b.reference_id=r AND b.operation_id=op AND b.payload_mac=mac AND b.direction='inbound'
                AND b.revoked_at IS NULL AND b.predecessor IS NULL FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            IF binding.status='proof_ready' THEN RETURN true; END IF;
            IF binding.status NOT IN ('pending','reconcile') THEN RETURN false; END IF;
            UPDATE integration.credential_bindings SET status='proof_ready',lease_id=NULL,lease_until=NULL,
                proof_confirmed_at=clock_timestamp(),proof_confirmed_by=session_user,proof_confirmation_id=c,proof_storage_version=1
                WHERE tenant_id=t AND reference_id=r;
            RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION platform.confirm_pending_proof_key(uuid,uuid,uuid,uuid,bytea,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.credential_bindings IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.credential_bindings NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.credential_bindings WHERE proof_confirmation_id IS NOT NULL)
                THEN RAISE EXCEPTION 'retain credential confirmation evidence'; END IF;
        END $f$;
        ALTER TABLE integration.credential_bindings FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.requires_installation_proof(uuid,uuid,text,text);
        DROP FUNCTION platform.confirm_pending_proof_key(uuid,uuid,uuid,uuid,bytea,uuid);
        ALTER TABLE integration.credential_bindings DROP COLUMN proof_confirmed_at,DROP COLUMN proof_confirmation_id,
            DROP COLUMN proof_confirmed_by,DROP COLUMN proof_storage_version,DROP CONSTRAINT credential_bindings_status_check,
            ADD CHECK(status IN ('pending','active','reconcile','revoked','quarantined'));
        """);
}
