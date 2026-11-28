using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// PostgreSQL has no pinned IDNA round-trip validator here; deny all A-labels
// until the DB boundary can validate them, including syntactically valid ones.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128160000_InstallationEgressAlabelGuard")]
public sealed class InstallationEgressAlabelGuard : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'egress A-label upgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_egress_policy_head,platform.installation_egress_policy_history IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN
          IF EXISTS(SELECT FROM platform.installation_egress_policy_head h CROSS JOIN LATERAL unnest(h.allowed_origins) o WHERE o ~ '(^https://|[.])xn--')
            OR EXISTS(SELECT FROM platform.installation_egress_policy_history h CROSS JOIN LATERAL unnest(h.allowed_origins) o WHERE o ~ '(^https://|[.])xn--') THEN
            RAISE EXCEPTION 'existing A-label policy requires reviewed migration';
          END IF;
        END $b$;
        CREATE OR REPLACE FUNCTION platform.is_canonical_installation_origin(p_value text)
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
              IF left(label,4)='xn--' THEN RETURN false; END IF;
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
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE OR REPLACE FUNCTION platform.is_canonical_installation_origin(p_value text)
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
        """);
}
