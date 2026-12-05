using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201015000_StageManifestRelease")]
public sealed class StageManifestRelease : Migration
{
    private const string PriorActions = "'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created','secret.binding.created','secret.binding.activated','secret.binding.pending','secret.binding.reconcile','secret.binding.revoked','secret.binding.recovered','secret.binding.quarantined','installation.approved'";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        ALTER TABLE integration.manifest_snapshots ADD COLUMN schema_bundle jsonb
            CHECK(jsonb_typeof(schema_bundle)='array');
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}},'installation.staged'));
        CREATE FUNCTION platform.can_stage_manifest(t uuid,i uuid,iss text,sub text)
        RETURNS boolean LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT platform.binding_manager(t,iss,sub) AND EXISTS (SELECT FROM integration.installations
                WHERE tenant_id=t AND id=i AND state NOT IN ('disabled','uninstalled'))
        $f$;
        REVOKE ALL ON FUNCTION platform.can_stage_manifest(uuid,uuid,text,text) FROM PUBLIC;
        CREATE FUNCTION platform.stage_manifest_release(t uuid,i uuid,m bytea,bundle jsonb,iss text,sub text,c uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE current_hash bytea; new_hash bytea; installation_state text; prior jsonb; prior_bundle jsonb; candidate jsonb;
            old_parts text[]; new_parts text[]; newer boolean; version_pattern constant text :=
                '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$';
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE THEN RETURN 'INSTALLATION_FORBIDDEN'; END IF;
            SELECT candidate_hash,state INTO current_hash,installation_state FROM integration.installations
                WHERE tenant_id=t AND id=i FOR UPDATE;
            IF NOT FOUND THEN RETURN 'INSTALLATION_NOT_FOUND'; END IF;
            IF installation_state IN ('disabled','uninstalled') THEN RETURN 'INSTALLATION_INACTIVE'; END IF;
            IF m IS NULL OR octet_length(m) NOT BETWEEN 1 AND 262144 OR jsonb_typeof(bundle) IS DISTINCT FROM 'array'
                THEN RETURN 'MANIFEST_SHAPE_INVALID'; END IF;
            candidate := convert_from(m,'UTF8')::jsonb;
            IF jsonb_typeof(candidate->'moduleId') IS DISTINCT FROM 'string'
                OR jsonb_typeof(candidate->'version') IS DISTINCT FROM 'string'
                OR candidate->>'version' !~ version_pattern THEN RETURN 'MANIFEST_SHAPE_INVALID'; END IF;
            new_hash := sha256(m);
            IF current_hash IS NOT NULL THEN
                SELECT convert_from(manifest,'UTF8')::jsonb,schema_bundle INTO prior,prior_bundle FROM integration.manifest_snapshots
                    WHERE tenant_id=t AND installation_id=i AND manifest_hash=current_hash;
                IF current_hash=new_hash THEN
                    IF prior_bundle IS DISTINCT FROM bundle THEN RETURN 'INSTALLATION_SCHEMA_CONFLICT'; END IF;
                    RETURN 'INSTALLATION_STAGED';
                END IF;
                IF prior->>'moduleId' IS DISTINCT FROM candidate->>'moduleId' OR
                    (prior->>'version' ~ version_pattern) IS NOT TRUE THEN RETURN 'INSTALLATION_RELEASE_STALE'; END IF;
                old_parts := string_to_array(prior->>'version','.');
                new_parts := string_to_array(candidate->>'version','.');
                -- Compare canonical decimal components without bounded numeric conversions.
                SELECT (length(new_parts[n]),new_parts[n] COLLATE "C") >
                    (length(old_parts[n]),old_parts[n] COLLATE "C") INTO newer FROM generate_series(1,3) n
                    WHERE new_parts[n]<>old_parts[n] ORDER BY n LIMIT 1;
                IF newer IS NOT TRUE THEN RETURN 'INSTALLATION_RELEASE_STALE'; END IF;
            END IF;
            INSERT INTO integration.manifest_snapshots(tenant_id,installation_id,manifest,schema_bundle) VALUES(t,i,m,bundle);
            UPDATE integration.installations SET candidate_hash=new_hash,revision=revision+1,state='pending_approval'
                WHERE tenant_id=t AND id=i;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,iss,sub,'installation.staged',i,jsonb_build_object('manifestHash',encode(new_hash,'hex')),c::text);
            RETURN 'INSTALLATION_STAGED';
        END $f$;
        REVOKE ALL ON FUNCTION platform.stage_manifest_release(uuid,uuid,bytea,jsonb,text,text,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        LOCK TABLE integration.manifest_snapshots IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.manifest_snapshots NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.manifest_snapshots WHERE schema_bundle IS NOT NULL) THEN
                RAISE EXCEPTION 'staged schema snapshots exist; use a forward fix';
            END IF;
        END $f$;
        ALTER TABLE integration.manifest_snapshots FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.can_stage_manifest(uuid,uuid,text,text);
        DROP FUNCTION platform.stage_manifest_release(uuid,uuid,bytea,jsonb,text,text,uuid);
        ALTER TABLE integration.manifest_snapshots DROP COLUMN schema_bundle;
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK(action IN ({{PriorActions}}));
        """);
}
