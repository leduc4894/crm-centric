using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201038000_ProvedInboundLineage")]
public sealed class ProvedInboundLineage : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        CREATE FUNCTION integration.proved_inbound_binding(t uuid,i uuid,r uuid) RETURNS boolean
        LANGUAGE sql VOLATILE SET search_path=pg_catalog AS $f$
            WITH RECURSIVE lineage AS (
                SELECT c.rotation_parent,c.approval_revision,b.reference_id,b.predecessor,true AS current_proof
                FROM integration.installations x
                JOIN integration.installation_challenges c ON (c.tenant_id,c.installation_id,c.operation_id)=(x.tenant_id,x.id,x.active_proof_operation)
                JOIN integration.credential_bindings b ON (b.tenant_id,b.installation_id,b.reference_id,b.operation_id,b.key_id)=
                    (c.tenant_id,c.installation_id,c.credential_reference,c.credential_operation,c.key_id)
                WHERE t=nullif(current_setting('crm.tenant_id',true),'')::uuid AND x.tenant_id=t AND x.id=i
                    AND c.status='consumed' AND b.direction='inbound'
                UNION ALL
                SELECT c.rotation_parent,c.approval_revision,b.reference_id,b.predecessor,false
                FROM lineage child
                JOIN integration.installation_challenges c ON (c.tenant_id,c.installation_id,c.operation_id,c.credential_reference)=
                    (t,i,child.rotation_parent,child.predecessor)
                JOIN integration.credential_bindings b ON (b.tenant_id,b.installation_id,b.reference_id,b.operation_id,b.key_id)=
                    (c.tenant_id,c.installation_id,c.credential_reference,c.credential_operation,c.key_id)
                WHERE c.status='consumed' AND c.approval_revision<child.approval_revision AND b.direction='inbound'
            )
            SELECT EXISTS(SELECT FROM lineage l JOIN integration.credential_bindings b
                ON (b.tenant_id,b.installation_id,b.reference_id)=(t,i,l.reference_id)
                WHERE l.reference_id=r AND b.status='active' AND b.revoked_at IS NULL
                    AND ((l.current_proof AND b.expires_at IS NULL) OR b.expires_at>clock_timestamp()))
        $f$;
        REVOKE ALL ON FUNCTION integration.proved_inbound_binding(uuid,uuid,uuid) FROM PUBLIC;
        {{LiveInstallationAuthority.Reads(true, lineage: true)}}
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql($$"""
        LOCK TABLE integration.installation_challenges IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.installation_challenges NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.installation_challenges) THEN
            RAISE EXCEPTION 'retain inbound proof lineage; use a forward fix'; END IF; END $f$;
        ALTER TABLE integration.installation_challenges FORCE ROW LEVEL SECURITY;
        {{LiveInstallationAuthority.Reads(true)}}
        DROP FUNCTION integration.proved_inbound_binding(uuid,uuid,uuid);
        """);
}
