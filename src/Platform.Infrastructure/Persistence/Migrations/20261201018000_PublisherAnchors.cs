using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201018000_PublisherAnchors")]
public sealed class PublisherAnchors : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE integration.publisher_anchors(
            module_id text NOT NULL, key_id text NOT NULL, public_key bytea NOT NULL,
            fingerprint bytea GENERATED ALWAYS AS (sha256(public_key)) STORED,
            allowed_origins text[] NOT NULL, revision bigint NOT NULL DEFAULT 1,
            revoked boolean NOT NULL DEFAULT false, PRIMARY KEY(module_id,key_id)
        );
        CREATE TABLE integration.publisher_anchor_audit(
            module_id text NOT NULL, key_id text NOT NULL, revision bigint NOT NULL,
            action text NOT NULL, actor name NOT NULL, correlation_id uuid NOT NULL,
            recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(module_id,key_id,revision),
            FOREIGN KEY(module_id,key_id) REFERENCES integration.publisher_anchors
        );
        CREATE TABLE integration.publisher_revocation_work(
            module_id text NOT NULL,key_id text NOT NULL, revision bigint NOT NULL,
            PRIMARY KEY(module_id,key_id,revision),
            FOREIGN KEY(module_id,key_id,revision) REFERENCES integration.publisher_anchor_audit
        );
        REVOKE ALL ON integration.publisher_anchors,integration.publisher_anchor_audit,
            integration.publisher_revocation_work FROM PUBLIC;

        CREATE FUNCTION platform.enroll_publisher(m text,k text,p bytea,origins text[],c uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE origin text; parts text[]; hostname text;
        BEGIN
            IF m IS NULL OR length(m)>128 OR m !~ '^[a-z0-9]+([.][a-z0-9-]+)+$'
                OR k IS NULL OR k !~ '^[A-Za-z0-9_-]{1,64}$' OR octet_length(p) IS DISTINCT FROM 32
                OR c IS NULL OR cardinality(origins) IS NULL OR cardinality(origins)=0
                OR array_ndims(origins)<>1 OR cardinality(origins)<>(SELECT count(DISTINCT s) FROM unnest(origins) s)
                THEN RETURN 'PUBLISHER_ANCHOR_INVALID'; END IF;
            FOREACH origin IN ARRAY origins LOOP
                parts := regexp_match(origin,'^https://([a-z0-9.-]+|\[[0-9a-f:.]+\])(:([1-9][0-9]{0,4}))?$');
                IF parts IS NULL OR parts[3]::int=443 OR parts[3]::int>65535 THEN RETURN 'PUBLISHER_ANCHOR_INVALID'; END IF;
                hostname := parts[1];
                IF left(hostname,1)='[' THEN
                    IF '['||host(trim(both '[]' from hostname)::inet)||']'<>hostname THEN RETURN 'PUBLISHER_ANCHOR_INVALID'; END IF;
                ELSIF hostname ~ '^(0x[0-9a-f]+|[0-9]+)([.](0x[0-9a-f]+|[0-9]+))*$' THEN
                    IF hostname !~ '^([0-9]{1,3}[.]){3}[0-9]{1,3}$' OR host(hostname::inet)<>hostname THEN
                        RETURN 'PUBLISHER_ANCHOR_INVALID';
                    END IF;
                ELSIF length(hostname)>253 OR EXISTS(SELECT FROM unnest(string_to_array(hostname,'.')) label
                    WHERE label !~ '^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$') THEN RETURN 'PUBLISHER_ANCHOR_INVALID';
                END IF;
            END LOOP;
            INSERT INTO integration.publisher_anchors(module_id,key_id,public_key,allowed_origins)
                VALUES(m,k,p,origins) ON CONFLICT DO NOTHING;
            IF NOT FOUND THEN RETURN 'PUBLISHER_KEY_ID_RESERVED'; END IF;
            INSERT INTO integration.publisher_anchor_audit(module_id,key_id,revision,action,actor,correlation_id)
                VALUES(m,k,1,'enrolled',session_user,c);
            RETURN 'PUBLISHER_ENROLLED';
        EXCEPTION WHEN invalid_text_representation THEN RETURN 'PUBLISHER_ANCHOR_INVALID';
        END $f$;

        CREATE FUNCTION platform.revoke_publisher(m text,k text,c uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE prior integration.publisher_anchors%ROWTYPE;
        BEGIN
            IF c IS NULL THEN RETURN 'PUBLISHER_ANCHOR_INVALID'; END IF;
            SELECT * INTO prior FROM integration.publisher_anchors WHERE module_id=m AND key_id=k FOR UPDATE;
            IF NOT FOUND THEN RETURN 'PUBLISHER_ANCHOR_UNKNOWN'; END IF;
            IF prior.revoked THEN RETURN 'PUBLISHER_ALREADY_REVOKED'; END IF;
            UPDATE integration.publisher_anchors SET revoked=true,revision=prior.revision+1 WHERE module_id=m AND key_id=k;
            INSERT INTO integration.publisher_anchor_audit(module_id,key_id,revision,action,actor,correlation_id)
                VALUES(m,k,prior.revision+1,'revoked',session_user,c);
            INSERT INTO integration.publisher_revocation_work VALUES(m,k,prior.revision+1);
            RETURN 'PUBLISHER_REVOKED';
        END $f$;
        REVOKE ALL ON FUNCTION platform.enroll_publisher(text,text,bytea,text[],uuid),
            platform.revoke_publisher(text,text,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        LOCK TABLE integration.publisher_anchors IN ACCESS EXCLUSIVE MODE;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.publisher_anchors) THEN
            RAISE EXCEPTION 'PUBLISHER_TRUST_HISTORY_EXISTS'; END IF; END $f$;
        DROP FUNCTION platform.revoke_publisher(text,text,uuid),platform.enroll_publisher(text,text,bytea,text[],uuid);
        DROP TABLE integration.publisher_revocation_work,integration.publisher_anchor_audit,integration.publisher_anchors;
        """);
}
