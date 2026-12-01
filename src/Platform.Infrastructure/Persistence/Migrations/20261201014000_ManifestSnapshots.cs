using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201014000_ManifestSnapshots")]
public sealed class ManifestSnapshots : Migration
{
    private const string PriorActions = "'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','secret.binding.created','secret.binding.activated','secret.binding.pending','secret.binding.reconcile','secret.binding.revoked','secret.binding.recovered','secret.binding.quarantined'";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        CREATE TABLE integration.manifest_snapshots (
            tenant_id uuid NOT NULL,
            installation_id uuid NOT NULL,
            manifest bytea NOT NULL CHECK(octet_length(manifest) BETWEEN 1 AND 262144),
            manifest_hash bytea GENERATED ALWAYS AS (sha256(manifest)) STORED,
            PRIMARY KEY(tenant_id,installation_id,manifest_hash),
            FOREIGN KEY(tenant_id,installation_id) REFERENCES integration.installations(tenant_id,id)
        );
        ALTER TABLE integration.manifest_snapshots ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.manifest_snapshots FORCE ROW LEVEL SECURITY;
        CREATE POLICY snapshot_read ON integration.manifest_snapshots FOR SELECT
            USING(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        CREATE POLICY snapshot_append ON integration.manifest_snapshots FOR INSERT
            WITH CHECK(tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        ALTER TABLE integration.installations
            ADD COLUMN state text NOT NULL DEFAULT 'discovered' CHECK(state IN
                ('discovered','validated','pending_approval','active','degraded','disabled','uninstalled')),
            ADD COLUMN candidate_hash bytea,
            ADD COLUMN approved_hash bytea,
            ADD COLUMN revision bigint NOT NULL DEFAULT 1,
            ADD COLUMN granted_scopes text[] NOT NULL DEFAULT '{}',
            ADD FOREIGN KEY(tenant_id,id,candidate_hash) REFERENCES integration.manifest_snapshots,
            ADD FOREIGN KEY(tenant_id,id,approved_hash) REFERENCES integration.manifest_snapshots;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}},'installation.approved'));
        CREATE FUNCTION platform.approve_snapshot(t uuid,i uuid,h bytea,v bigint,grants text[],iss text,sub text,c uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE current_hash bytea; current_revision bigint; current_state text; permissions jsonb;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN 'INSTALLATION_FORBIDDEN'; END IF;
            SELECT candidate_hash,revision,state INTO current_hash,current_revision,current_state FROM integration.installations
                WHERE tenant_id=t AND id=i FOR UPDATE;
            IF NOT FOUND THEN RETURN 'INSTALLATION_NOT_FOUND'; END IF;
            IF current_state <> 'pending_approval' OR current_hash IS NULL OR h IS DISTINCT FROM current_hash OR v IS DISTINCT FROM current_revision
                THEN RETURN 'INSTALLATION_STALE'; END IF;
            SELECT convert_from(manifest,'UTF8')::jsonb->'permissions' INTO permissions FROM integration.manifest_snapshots
                WHERE tenant_id=t AND installation_id=i AND manifest_hash=h;
            IF jsonb_typeof(permissions) IS DISTINCT FROM 'array' OR grants IS NULL
                OR cardinality(grants)<>(SELECT count(DISTINCT s) FROM unnest(grants) s)
                OR EXISTS(SELECT FROM unnest(grants) s WHERE NOT permissions ? s)
                THEN RETURN 'INSTALLATION_SCOPE_DENIED'; END IF;
            UPDATE integration.installations SET revision=revision+1,approved_hash=h,granted_scopes=grants
                WHERE tenant_id=t AND id=i;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,iss,sub,'installation.approved',i,
                    jsonb_build_object('manifestHash',encode(h,'hex'),'grantCount',cardinality(grants),'revision',v+1),c::text);
            RETURN 'INSTALLATION_APPROVED';
        END $f$;
        CREATE FUNCTION platform.catalog_descriptors(t uuid,i uuid,iss text,sub text)
        RETURNS TABLE(kind text,descriptor jsonb)
        LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT group_name,item
            FROM integration.installations inst
            JOIN integration.manifest_snapshots snap ON (snap.tenant_id,snap.installation_id,snap.manifest_hash)
                =(inst.tenant_id,inst.id,inst.approved_hash)
            CROSS JOIN (VALUES ('events'),('actions'),('panels')) groups(group_name)
            CROSS JOIN LATERAL jsonb_array_elements(convert_from(snap.manifest,'UTF8')::jsonb->group_name) items(item)
            WHERE inst.tenant_id=t AND inst.id=i AND inst.state IN ('active','degraded')
                AND inst.candidate_hash=inst.approved_hash AND platform.binding_manager(t,iss,sub)
                AND jsonb_typeof(item->'requiredScopes')='array'
                AND NOT EXISTS (SELECT FROM jsonb_array_elements_text(item->'requiredScopes') scopes(s)
                    WHERE (s=ANY(inst.granted_scopes)) IS NOT TRUE)
        $f$;
        REVOKE ALL ON FUNCTION platform.catalog_descriptors(uuid,uuid,text,text) FROM PUBLIC;
        REVOKE ALL ON FUNCTION platform.approve_snapshot(uuid,uuid,bytea,bigint,text[],text,text,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql($$"""
            LOCK TABLE integration.manifest_snapshots IN ACCESS EXCLUSIVE MODE;
            ALTER TABLE integration.manifest_snapshots NO FORCE ROW LEVEL SECURITY;
            DO $f$ BEGIN
                IF EXISTS (SELECT FROM integration.manifest_snapshots) THEN
                    RAISE EXCEPTION 'installation snapshots exist; use a forward fix';
                END IF;
            END $f$;
            DROP FUNCTION platform.catalog_descriptors(uuid,uuid,text,text);
            DROP FUNCTION platform.approve_snapshot(uuid,uuid,bytea,bigint,text[],text,text,uuid);
            ALTER TABLE integration.installations DROP COLUMN candidate_hash, DROP COLUMN approved_hash,
                DROP COLUMN revision, DROP COLUMN granted_scopes, DROP COLUMN state;
            DROP TABLE integration.manifest_snapshots;
            ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
            ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}}));
            """);
}
