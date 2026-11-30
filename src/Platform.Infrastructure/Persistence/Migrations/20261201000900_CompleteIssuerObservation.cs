using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201000900_CompleteIssuerObservation")]
public sealed class CompleteIssuerObservation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql("""
        ALTER TABLE platform.primary_issuer_observation_grants ADD COLUMN complete_digest bytea CHECK(octet_length(complete_digest)=32);
        CREATE FUNCTION platform.complete_issuer_observation_snapshot(t uuid,i uuid,w uuid,lease bigint,g uuid,cert bytea)
        RETURNS TABLE(clients jsonb,digest bytea)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp SET TimeZone='UTC' SET bytea_output='hex' AS $f$
        DECLARE anchor record; receipt uuid[]; actual uuid[];
        BEGIN
          SELECT * INTO anchor FROM platform.primary_issuer_observation_snapshot(t,i,w,lease,g,cert);
          IF NOT FOUND THEN RETURN; END IF;
          SELECT r.operation_ids INTO receipt FROM platform.issuer_authority_prepared_receipts r
            WHERE (r.tenant_id,r.installation_id,r.work_id,r.claim_token)=(t,i,w,lease) FOR SHARE;
          IF cardinality(receipt) NOT BETWEEN 1 AND 128 OR receipt IS NULL THEN RETURN; END IF;
          SELECT array_agg(q.operation_id ORDER BY q.operation_id),
              jsonb_agg(jsonb_build_object('issuer',q.issuer,'audience',q.audience,'gate',q.gate,'scopes',q.scopes) ORDER BY q.audience COLLATE "C"),
              sha256(convert_to(jsonb_build_array(encode(anchor.digest,'hex'),jsonb_agg(q.details ORDER BY q.audience COLLATE "C"))::text,'UTF8'))
            INTO actual,clients,digest
            FROM (SELECT x.operation_id,b.issuer,b.audience,x.gate_audience AS gate,x.scopes,
                        jsonb_build_array(to_jsonb(b),to_jsonb(x)) AS details
              FROM platform.installation_issuer_bindings b JOIN platform.installation_issuer_provision_intents x
                ON (x.tenant_id,x.installation_id,x.generation_id,x.operation_id,x.approval_revision,x.audience,x.admin_origin,x.realm)=
                   (b.tenant_id,b.installation_id,b.generation_id,b.client_uuid,b.approval_revision,b.audience,b.admin_origin,b.realm)
              JOIN platform.integration_receiver_trust_head h ON h.singleton AND h.revision=b.receiver_revision
              JOIN platform.installation_egress_policy_head eh ON eh.singleton AND b.audience=ANY(eh.allowed_origins)
              WHERE (b.tenant_id,b.installation_id,b.generation_id)=(t,i,g) AND x.work_id=w AND x.state='client_disabled'
                AND x.retirement_state='pending' AND b.issuer=anchor.issuer AND x.gate_audience=anchor.gate
                AND b.issuer=x.admin_origin||'/realms/'||x.realm AND x.operation_id=ANY(receipt)
              ORDER BY x.operation_id FOR SHARE OF b,x,h,eh) q;
          IF actual IS DISTINCT FROM ARRAY(SELECT op FROM unnest(receipt) op ORDER BY op)
            OR cardinality(actual)<>(SELECT count(*) FROM platform.installation_issuer_bindings b
                WHERE (b.tenant_id,b.installation_id,b.generation_id)=(t,i,g))
            OR cardinality(actual)<>(SELECT count(*) FROM platform.installation_issuer_provision_intents x
                WHERE (x.tenant_id,x.installation_id,x.generation_id)=(t,i,g)) THEN RETURN; END IF;
          RETURN NEXT;
        END $f$;
        REVOKE ALL ON FUNCTION platform.complete_issuer_observation_snapshot(uuid,uuid,uuid,bigint,uuid,bytea) FROM PUBLIC;
        CREATE FUNCTION platform.read_complete_issuer_observation(ticket uuid,capability bytea,cert bytea)
        RETURNS TABLE(installation uuid,generation uuid,issuer text,audience text,gate text,scopes text[],digest bytea,remaining_micros bigint)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $f$
        DECLARE d platform.primary_issuer_observation_grants; p record; complete record;
        BEGIN
          SELECT * INTO p FROM platform.read_primary_issuer_observation(ticket,capability,cert);
          IF NOT FOUND THEN RETURN; END IF;
          SELECT * INTO d FROM platform.primary_issuer_observation_grants q WHERE q.id=ticket AND q.complete_digest IS NOT NULL FOR SHARE;
          IF NOT FOUND THEN RETURN; END IF;
          SELECT * INTO complete FROM platform.complete_issuer_observation_snapshot(d.tenant,d.installation,d.work,d.lease,d.generation,cert);
          IF NOT FOUND OR complete.digest<>d.complete_digest THEN RETURN; END IF;
          RETURN QUERY SELECT d.installation,d.generation,s.issuer,s.audience,s.gate,s.scopes,complete.digest,p.remaining_micros
            FROM jsonb_to_recordset(complete.clients) AS s(issuer text,audience text,gate text,scopes text[]) ORDER BY s.audience COLLATE "C";
        END $f$;
        REVOKE ALL ON FUNCTION platform.read_complete_issuer_observation(uuid,bytea,bytea) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder)=>migrationBuilder.Sql("""
        LOCK TABLE platform.primary_issuer_observation_grants IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN IF EXISTS(SELECT FROM platform.primary_issuer_observation_grants WHERE complete_digest IS NOT NULL)
          THEN RAISE EXCEPTION 'complete issuer observation grants exist; use forward fix'; END IF; END $b$;
        DROP FUNCTION platform.read_complete_issuer_observation(uuid,bytea,bytea);
        DROP FUNCTION platform.complete_issuer_observation_snapshot(uuid,uuid,uuid,bigint,uuid,bytea);
        ALTER TABLE platform.primary_issuer_observation_grants DROP COLUMN complete_digest;
        """);
}
