using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201019000_PublisherLiteralOrigin")]
public sealed class PublisherLiteralOrigin : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE OR REPLACE FUNCTION platform.enroll_publisher(m text,k text,p bytea,origins text[],c uuid)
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
                    IF family(trim(both '[]' from hostname)::inet)<>6
                        OR '['||host(trim(both '[]' from hostname)::inet)||']'<>hostname THEN
                        RETURN 'PUBLISHER_ANCHOR_INVALID';
                    END IF;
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
        """);

    // The hardened signature and output are compatible with migration 180.
    // Preserve canonical-origin enforcement when rolling back this release.
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
