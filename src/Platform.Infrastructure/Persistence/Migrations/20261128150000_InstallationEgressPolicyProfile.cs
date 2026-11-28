using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128150000_InstallationEgressPolicyProfile")]
public sealed class InstallationEgressPolicyProfile : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'egress profile upgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_egress_policy_head,platform.installation_egress_policy_history IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN IF EXISTS(SELECT FROM platform.installation_egress_policy_history) THEN
          RAISE EXCEPTION 'existing egress policy history requires reviewed migration'; END IF; END $b$;
        ALTER TABLE platform.installation_egress_policy_history ADD COLUMN allowed_origins text[] NOT NULL;
        ALTER TABLE platform.installation_egress_policy_history ADD COLUMN content_hash bytea NOT NULL CHECK(octet_length(content_hash)=32);
        CREATE FUNCTION platform.is_canonical_installation_origin(p_value text)
        RETURNS boolean LANGUAGE plpgsql IMMUTABLE SET search_path=pg_catalog AS $f$
        DECLARE a text; h text; port text; suffix text; label text; ip inet; close_index integer; numeric_like boolean:=true;
        BEGIN
          IF p_value IS NULL OR length(p_value)>2048 OR left(p_value,8)<>'https://' THEN RETURN false; END IF;
          a:=substring(p_value from 9);
          IF a='' OR a ~ '[/@?#[:space:][:cntrl:]]' OR position(chr(92) in a)>0 THEN RETURN false; END IF;
          IF left(a,1)='[' THEN
            close_index:=strpos(a,']');
            IF close_index<3 THEN RETURN false; END IF;
            h:=substring(a from 2 for close_index-2); suffix:=substring(a from close_index+1);
            IF position('%' in h)>0 THEN RETURN false; END IF;
            BEGIN ip:=h::inet; EXCEPTION WHEN invalid_text_representation THEN RETURN false; END;
            IF family(ip)<>6 OR ip <<= '::ffff:0:0/96'::inet OR host(ip)<>h THEN RETURN false; END IF;
          ELSE
            IF length(a)-length(replace(a,':',''))>1 THEN RETURN false; END IF;
            h:=split_part(a,':',1); suffix:=substring(a from length(h)+1);
            IF length(h) NOT BETWEEN 1 AND 253 OR h !~ '^[a-z0-9]([a-z0-9.-]*[a-z0-9])?$' THEN RETURN false; END IF;
            FOREACH label IN ARRAY string_to_array(h,'.') LOOP
              IF length(label) NOT BETWEEN 1 AND 63 OR label !~ '^[a-z0-9]([a-z0-9-]*[a-z0-9])?$' THEN RETURN false; END IF;
              IF label !~ '^([0-9]+|0x[0-9a-f]+)$' THEN numeric_like:=false; END IF;
            END LOOP;
            IF numeric_like THEN
              BEGIN ip:=h::inet; EXCEPTION WHEN invalid_text_representation THEN RETURN false; END;
              IF family(ip)<>4 OR host(ip)<>h OR cardinality(string_to_array(h,'.'))<>4 THEN RETURN false; END IF;
            END IF;
          END IF;
          IF suffix<>'' THEN
            IF left(suffix,1)<>':' THEN RETURN false; END IF;
            port:=substring(suffix from 2);
            IF port !~ '^[0-9]{1,5}$' OR (length(port)>1 AND left(port,1)='0') THEN RETURN false; END IF;
            IF port::integer NOT BETWEEN 1 AND 65535 OR port::integer=443 THEN RETURN false; END IF;
          END IF;
          RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION platform.is_canonical_installation_origin(text) FROM PUBLIC;
        CREATE OR REPLACE FUNCTION platform.replace_installation_egress_policy(p_origins text[],p_correlation uuid,p_expected bigint)
        RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_revision bigint;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'egress policy requires read committed'; END IF;
          IF p_origins IS NULL OR cardinality(p_origins)>1024 OR array_position(p_origins,NULL) IS NOT NULL OR p_correlation IS NULL OR p_expected IS NULL OR p_expected<0
            OR (SELECT count(DISTINCT o) FROM unnest(p_origins) o)<>cardinality(p_origins)
            OR EXISTS(SELECT FROM unnest(p_origins) o WHERE NOT platform.is_canonical_installation_origin(o)) THEN RAISE EXCEPTION 'invalid egress policy'; END IF;
          SELECT h.revision INTO v_revision FROM platform.installation_egress_policy_head h WHERE h.singleton FOR UPDATE;
          IF NOT FOUND OR v_revision<>p_expected THEN RAISE EXCEPTION 'egress policy revision conflict'; END IF;
          v_revision:=v_revision+1;
          UPDATE platform.installation_egress_policy_head SET revision=v_revision,allowed_origins=p_origins WHERE singleton;
          INSERT INTO platform.installation_egress_policy_history(revision,actor_role,correlation_id,allowed_origins,content_hash)
            VALUES(v_revision,session_user,p_correlation,p_origins,sha256(convert_to(array_to_json(p_origins)::text,'UTF8')));
          RETURN v_revision;
        END $f$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'egress profile downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_egress_policy_head,platform.installation_egress_policy_history IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN IF EXISTS(SELECT FROM platform.installation_egress_policy_history) THEN RAISE EXCEPTION 'egress policy history exists; use a forward fix'; END IF; END $b$;
        DROP FUNCTION platform.is_canonical_installation_origin(text);
        ALTER TABLE platform.installation_egress_policy_history DROP COLUMN content_hash,DROP COLUMN allowed_origins;
        CREATE OR REPLACE FUNCTION platform.replace_installation_egress_policy(p_origins text[],p_correlation uuid,p_expected bigint)
        RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_revision bigint;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'egress policy requires read committed'; END IF;
          IF p_origins IS NULL OR cardinality(p_origins)>1024 OR array_position(p_origins,NULL) IS NOT NULL OR p_correlation IS NULL OR p_expected IS NULL OR p_expected<0
            OR (SELECT count(DISTINCT o) FROM unnest(p_origins) o)<>cardinality(p_origins) THEN RAISE EXCEPTION 'invalid egress policy'; END IF;
          SELECT h.revision INTO v_revision FROM platform.installation_egress_policy_head h WHERE h.singleton FOR UPDATE;
          IF NOT FOUND OR v_revision<>p_expected THEN RAISE EXCEPTION 'egress policy revision conflict'; END IF;
          v_revision:=v_revision+1;
          UPDATE platform.installation_egress_policy_head SET revision=v_revision,allowed_origins=p_origins WHERE singleton;
          INSERT INTO platform.installation_egress_policy_history(revision,actor_role,correlation_id) VALUES(v_revision,session_user,p_correlation);
          RETURN v_revision;
        END $f$;
        """);
}
