using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201017000_ReviewGuards")]
public sealed class ReviewGuards : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => Apply(migrationBuilder, true);
    protected override void Down(MigrationBuilder migrationBuilder) => Apply(migrationBuilder, false);

    private static void Apply(MigrationBuilder migrationBuilder, bool guarded)
    {
        // A null MAC is the lookup-only reconciliation path for both operation kinds.
        var kindGuard = guarded ? "AND (mac IS NULL OR b.predecessor IS NULL)" : "";
        // The operator trust source must be available at approval commit time. A stored
        // staging proof alone cannot authorize this transition.
        var approve = guarded ? "RETURN 'PUBLISHER_TRUST_UNAVAILABLE';" : """
            UPDATE integration.installations SET revision=revision+1,approved_hash=h,granted_scopes=grants
                WHERE tenant_id=t AND id=i;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,iss,sub,'installation.approved',i,
                    jsonb_build_object('manifestHash',encode(h,'hex'),'grantCount',cardinality(grants),'revision',v+1),c::text);
            RETURN 'INSTALLATION_APPROVED';
            """;
        migrationBuilder.Sql($$"""
        CREATE OR REPLACE FUNCTION platform.secret_intent(t uuid,i uuid,d text,op uuid,mac bytea,iss text,sub text,c uuid)
        RETURNS TABLE(ref uuid,state text,expected_mac bytea)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE r uuid;
        BEGIN
            IF platform.binding_manager(t,iss,sub) IS NOT TRUE OR NOT EXISTS
                (SELECT FROM integration.installations WHERE tenant_id=t AND id=i) THEN RETURN; END IF;
            -- Serialize first attempts across instances, including attempts with inconsistent scope.
            PERFORM pg_advisory_xact_lock(hashtextextended(t::text || op::text,0));
            SELECT reference_id INTO r FROM integration.credential_bindings WHERE tenant_id=t AND operation_id=op;
            IF r IS NULL AND mac IS NOT NULL THEN
                r := platform.create_secret_binding(t,i,d,op::text,iss,sub,c);
                UPDATE integration.credential_bindings SET operation_id=op,payload_mac=mac WHERE tenant_id=t AND reference_id=r;
            END IF;
            RETURN QUERY SELECT b.reference_id,b.status,b.payload_mac FROM integration.credential_bindings b
                WHERE b.tenant_id=t AND b.installation_id=i AND b.direction=d AND b.operation_id=op {{kindGuard}} FOR UPDATE;
        END $f$;
        CREATE OR REPLACE FUNCTION platform.approve_snapshot(t uuid,i uuid,h bytea,v bigint,grants text[],iss text,sub text,c uuid)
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
            {{approve}}
        END $f$;
        """);
    }
}
