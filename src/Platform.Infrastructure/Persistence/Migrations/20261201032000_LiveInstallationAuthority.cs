using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201032000_LiveInstallationAuthority")]
public sealed class LiveInstallationAuthority : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        ALTER TABLE integration.installation_challenges DROP CONSTRAINT installation_challenges_status_check,
            ADD CHECK(status IN ('pending','invalidated','consumed')),
            ADD CONSTRAINT challenge_installation_operation UNIQUE(tenant_id,installation_id,operation_id);
        ALTER TABLE integration.installations ADD COLUMN active_proof_operation uuid,
            ADD FOREIGN KEY(tenant_id,id,active_proof_operation)
            REFERENCES integration.installation_challenges(tenant_id,installation_id,operation_id);

        CREATE FUNCTION integration.clear_obsolete_activation() RETURNS trigger
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            IF NEW.state NOT IN ('active','degraded') OR NEW.approved_hash IS DISTINCT FROM OLD.approved_hash
                OR NEW.candidate_hash IS DISTINCT FROM OLD.candidate_hash OR NEW.granted_scopes IS DISTINCT FROM OLD.granted_scopes THEN
                NEW.active_proof_operation:=NULL;
            END IF;
            RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION integration.clear_obsolete_activation() FROM PUBLIC;
        CREATE TRIGGER clear_obsolete_activation BEFORE UPDATE OF state,candidate_hash,approved_hash,granted_scopes
            ON integration.installations FOR EACH ROW EXECUTE FUNCTION integration.clear_obsolete_activation();

        CREATE FUNCTION integration.live_installation_authority(t uuid,i uuid) RETURNS boolean
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE proof uuid;
        BEGIN
            IF t IS NULL OR t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RETURN false; END IF;
            SELECT c.operation_id INTO proof FROM integration.installations x
                JOIN integration.installation_challenges c ON (c.tenant_id,c.installation_id,c.operation_id)=(x.tenant_id,x.id,x.active_proof_operation)
                JOIN integration.publisher_anchors a ON (a.module_id,a.key_id,a.fingerprint,a.revision)
                    =(c.module_id,c.signing_key,c.fingerprint,c.anchor_revision)
                WHERE x.tenant_id=t AND x.id=i AND NOT a.revoked AND c.origin=ANY(a.allowed_origins)
                FOR SHARE OF a;
            IF NOT FOUND THEN RETURN false; END IF;
            PERFORM FROM integration.installations x JOIN integration.installation_challenges c
                ON (c.tenant_id,c.installation_id,c.operation_id)=(x.tenant_id,x.id,x.active_proof_operation)
                WHERE x.tenant_id=t AND x.id=i AND c.operation_id=proof AND c.status='consumed'
                    AND x.state IN ('active','degraded') AND x.approved_hash=c.manifest_hash AND x.candidate_hash=c.manifest_hash
                    AND x.granted_scopes=c.granted_scopes AND x.revision>c.approval_revision FOR SHARE OF x,c;
            RETURN FOUND;
        END $f$;
        REVOKE ALL ON FUNCTION integration.live_installation_authority(uuid,uuid) FROM PUBLIC;
        {{Reads(true)}}
        """);

    internal static string Reads(bool enabled, bool lineage = false, bool outbound = false) => $$"""
        CREATE OR REPLACE FUNCTION platform.catalog_descriptors(t uuid,i uuid,iss text,sub text)
        RETURNS TABLE(kind text,descriptor jsonb) LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN; END IF;
            {{(enabled ? "IF NOT integration.live_installation_authority(t,i) THEN RETURN; END IF;" : "")}}
            RETURN QUERY SELECT group_name,item FROM integration.installations inst
            JOIN integration.manifest_snapshots snap ON (snap.tenant_id,snap.installation_id,snap.manifest_hash)
                =(inst.tenant_id,inst.id,inst.approved_hash)
            CROSS JOIN (VALUES ('events'),('actions'),('panels')) groups(group_name)
            CROSS JOIN LATERAL jsonb_array_elements(convert_from(snap.manifest,'UTF8')::jsonb->group_name) items(item)
            WHERE inst.tenant_id=t AND inst.id=i AND inst.state IN ('active','degraded')
                AND inst.candidate_hash=inst.approved_hash
                AND jsonb_typeof(item->'requiredScopes')='array'
                AND NOT EXISTS(SELECT FROM jsonb_array_elements_text(item->'requiredScopes') scopes(s)
                    WHERE (s=ANY(inst.granted_scopes)) IS NOT TRUE);
        END $f$;
        CREATE OR REPLACE FUNCTION platform.eligible_secret(t uuid,i uuid,r uuid,iss text,sub text)
        RETURNS TABLE(direction text,operation_id uuid,payload_mac bytea)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN; END IF;
            {{(enabled ? "IF NOT integration.live_installation_authority(t,i) THEN RETURN; END IF;" : "")}}
            RETURN QUERY SELECT b.direction,b.operation_id,b.payload_mac FROM integration.credential_bindings b
                WHERE b.tenant_id=t AND b.installation_id=i AND b.reference_id=r AND b.status='active'
                  {{(lineage ? "AND (b.direction<>'inbound' OR integration.proved_inbound_binding(t,i,r))" : "")}}
                  {{(outbound ? "AND (b.direction<>'outbound' OR integration.outbound_binding_eligible(t,i,r))" : "")}}
                  AND b.operation_id IS NOT NULL AND b.revoked_at IS NULL AND (b.expires_at IS NULL OR b.expires_at>clock_timestamp())
                FOR SHARE OF b;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.read_secret_binding(t uuid,i uuid,r uuid,iss text,sub text)
        RETURNS TABLE(reference_id uuid,direction text,key_id text,status text)
        LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE live boolean := true;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN; END IF;
            {{(enabled ? "live:=integration.live_installation_authority(t,i);" : "")}}
            RETURN QUERY SELECT b.reference_id,b.direction,b.key_id,
                CASE WHEN b.status='active' AND b.expires_at<=clock_timestamp() THEN 'expired'
                    WHEN b.status='active' AND (NOT live {{(outbound ? "OR (b.direction='outbound' AND NOT integration.outbound_binding_eligible(t,i,r))" : "")}} {{(lineage ? "OR (b.direction='inbound' AND NOT integration.proved_inbound_binding(t,i,r))" : "")}}) THEN 'ineligible'
                    ELSE b.status END
            FROM integration.credential_bindings b WHERE b.tenant_id=t AND b.installation_id=i AND b.reference_id=r FOR SHARE OF b;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.inbound_binding(i uuid,k text) RETURNS TABLE(tenant_id uuid,reference_id uuid,status text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE prior_i text := current_setting('crm.lookup_installation',true);
            prior_k text := current_setting('crm.lookup_key',true); prior_t text := current_setting('crm.tenant_id',true);
            binding record;
        BEGIN
            PERFORM set_config('crm.lookup_installation',i::text,true),set_config('crm.lookup_key',k,true);
            SELECT b.tenant_id,b.reference_id,CASE WHEN b.revoked_at IS NOT NULL OR b.expires_at<=clock_timestamp()
                THEN 'revoked' ELSE b.status END AS status INTO binding
                FROM integration.credential_bindings b WHERE b.installation_id=i AND b.key_id=k AND b.direction='inbound';
            IF FOUND THEN
                tenant_id:=binding.tenant_id; reference_id:=binding.reference_id; status:=binding.status;
                {{(enabled ? $"""
                IF status='active' THEN
                    PERFORM set_config('crm.tenant_id',tenant_id::text,true);
                    IF NOT integration.live_installation_authority(tenant_id,i) {(lineage ? "OR NOT integration.proved_inbound_binding(tenant_id,i,binding.reference_id)" : "")} THEN status:='ineligible';
                    ELSE
                        SELECT CASE WHEN b.revoked_at IS NOT NULL OR b.expires_at<=clock_timestamp() THEN 'revoked' ELSE b.status END
                            INTO status FROM integration.credential_bindings b WHERE b.tenant_id=binding.tenant_id AND b.installation_id=i
                              AND b.reference_id=binding.reference_id AND b.direction='inbound' AND b.key_id=k FOR SHARE OF b;
                        IF NOT FOUND THEN status:='ineligible'; END IF;
                    END IF;
                    PERFORM set_config('crm.tenant_id',coalesce(prior_t,''),true);
                END IF;
                """ : "")}}
                RETURN NEXT;
            END IF;
            PERFORM set_config('crm.lookup_installation',coalesce(prior_i,''),true),set_config('crm.lookup_key',coalesce(prior_k,''),true);
        END $f$;
        """;

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        LOCK TABLE integration.installations IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.installations NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.installations) THEN
            RAISE EXCEPTION 'retain live installation authority; use a forward fix'; END IF; END $f$;
        ALTER TABLE integration.installations FORCE ROW LEVEL SECURITY;
        {{Reads(false)}}
        DROP TRIGGER clear_obsolete_activation ON integration.installations;
        DROP FUNCTION integration.clear_obsolete_activation(), integration.live_installation_authority(uuid,uuid);
        ALTER TABLE integration.installations DROP COLUMN active_proof_operation;
        ALTER TABLE integration.installation_challenges DROP CONSTRAINT installation_challenges_status_check,
            DROP CONSTRAINT challenge_installation_operation,
            ADD CHECK(status IN ('pending','invalidated'));
        """);
}
