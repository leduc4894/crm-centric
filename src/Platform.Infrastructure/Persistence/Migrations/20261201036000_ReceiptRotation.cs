using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201036000_ReceiptRotation")]
public sealed class ReceiptRotation : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql($$"""
        {{Confirmation(false)}}
        REVOKE ALL ON FUNCTION integration.confirm_rotation_key(uuid,uuid,uuid,uuid,bytea,uuid) FROM PUBLIC;
        {{ProofKeyEligibility.Definitions(true)}}
        """);

    internal static string Confirmation(bool issue) => $$"""
        CREATE OR REPLACE FUNCTION integration.confirm_rotation_key(t uuid,i uuid,r uuid,op uuid,mac bytea,c uuid)
        RETURNS boolean LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE prior uuid; current_reference uuid; binding integration.credential_bindings;
            {{(issue ? "parent integration.installation_challenges; rev bigint; issued bigint; new_op uuid; failed uuid;" : "")}}
        BEGIN
            {{(issue ? """
            SELECT j.* INTO parent FROM integration.installations x JOIN integration.installation_challenges j
                ON (x.tenant_id,x.id,x.active_proof_operation)=(j.tenant_id,j.installation_id,j.operation_id)
                WHERE x.tenant_id=t AND x.id=i;
            IF NOT FOUND THEN RETURN false; END IF;
            PERFORM FROM integration.publisher_anchors a WHERE a.module_id=parent.module_id AND a.key_id=parent.signing_key FOR UPDATE;
            SELECT revision INTO rev FROM integration.installations x WHERE x.tenant_id=t AND x.id=i
                AND x.active_proof_operation=parent.operation_id FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            """ : "")}}
            IF NOT integration.live_installation_authority(t,i) THEN RETURN false; END IF;
            SELECT j.credential_reference INTO current_reference FROM integration.installations x
                JOIN integration.installation_challenges j ON (j.tenant_id,j.installation_id,j.operation_id)
                    =(x.tenant_id,x.id,x.active_proof_operation)
                WHERE x.tenant_id=t AND x.id=i;
            SELECT * INTO binding FROM integration.credential_bindings b WHERE b.tenant_id=t AND b.installation_id=i
                AND b.reference_id=r AND b.operation_id=op AND b.payload_mac=mac AND b.direction='inbound'
                AND b.predecessor=current_reference AND b.revoked_at IS NULL AND b.expires_at IS NULL
                AND b.status IN ('pending','reconcile','proof_ready') FOR UPDATE;
            IF NOT FOUND THEN RETURN false; END IF;
            SELECT b.reference_id INTO prior FROM integration.credential_bindings b
                WHERE b.tenant_id=t AND b.installation_id=i AND b.reference_id=binding.predecessor AND b.direction='inbound'
                    AND b.revoked_at IS NULL AND b.expires_at IS NULL AND b.status='active' FOR SHARE;
            IF NOT FOUND THEN RETURN false; END IF;
            {{(issue ? """
            IF EXISTS(SELECT FROM integration.installation_challenges j WHERE j.tenant_id=t AND j.installation_id=i AND j.credential_reference=r)
                THEN RETURN binding.status='proof_ready' AND EXISTS(SELECT FROM integration.installation_challenges j
                    WHERE j.tenant_id=t AND j.installation_id=i AND j.credential_reference=r AND j.status='pending'
                      AND j.approval_revision=rev AND j.rotation_parent=parent.operation_id); END IF;
            """ : "IF binding.status='proof_ready' THEN RETURN true; END IF;")}}
            UPDATE integration.credential_bindings SET status='proof_ready',lease_id=NULL,lease_until=NULL,
                proof_confirmed_at=clock_timestamp(),proof_confirmed_by=session_user,proof_confirmation_id=c,proof_storage_version=1
                WHERE tenant_id=t AND reference_id=r;
            {{(issue ? """
            PERFORM integration.close_challenge(t,j.operation_id,'CHALLENGE_BINDING_INVALID',c)
                FROM integration.installation_challenges j WHERE j.tenant_id=t AND j.installation_id=i
                    AND j.rotation_parent=parent.operation_id AND j.status='pending';
            SELECT j.operation_id INTO failed FROM integration.installation_challenges j
                WHERE j.tenant_id=t AND j.installation_id=i AND j.rotation_parent=parent.operation_id AND j.status='invalidated'
                  AND EXISTS(SELECT FROM integration.challenge_remediations m WHERE m.tenant_id=t AND m.operation_id=j.operation_id AND m.successor_operation IS NULL)
                ORDER BY j.approval_revision DESC LIMIT 1;
            UPDATE integration.installations SET revision=revision+1 WHERE tenant_id=t AND id=i;
            issued:=floor(extract(epoch FROM clock_timestamp()))::bigint;
            INSERT INTO integration.installation_challenges(tenant_id,installation_id,approval_revision,module_id,signing_key,anchor_revision,
                fingerprint,origin,manifest_url,manifest_hash,granted_scopes,source,credential_reference,credential_operation,key_id,nonce,
                issued_at,expires_at,correlation_id,rotation_parent,predecessor_operation)
                VALUES(t,i,rev+1,parent.module_id,parent.signing_key,parent.anchor_revision,parent.fingerprint,parent.origin,parent.manifest_url,
                    parent.manifest_hash,parent.granted_scopes,parent.source,r,op,binding.key_id,
                    sha256(uuid_send(gen_random_uuid())||uuid_send(gen_random_uuid())||uuid_send(gen_random_uuid())),issued,issued+300,c,parent.operation_id,failed)
                RETURNING operation_id INTO new_op;
            UPDATE integration.challenge_remediations SET successor_operation=new_op WHERE tenant_id=t AND operation_id=failed;
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),t,'postgres',session_user,'installation.rotation_requested',i,
                    jsonb_build_object('operationId',new_op,'previousProof',parent.operation_id,'revision',rev+1)::text,c::text);
            """ : "")}}
            RETURN true;
        END $f$;
        """;

    protected override void Down(MigrationBuilder migrations)
    {
        migrations.Sql(ProofKeyEligibility.Definitions(false, replace: true));
        migrations.Sql("DROP FUNCTION integration.confirm_rotation_key(uuid,uuid,uuid,uuid,bytea,uuid)");
    }
}
