using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128190000_InstallationEgressNetworks")]
public sealed class InstallationEgressNetworks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'egress network upgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_egress_policy_head,platform.installation_egress_policy_history,platform.installation_bootstrap_permits IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          IF EXISTS(SELECT FROM platform.installation_egress_policy_history) THEN RAISE EXCEPTION 'existing egress policy requires reviewed network migration'; END IF;
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_bootstrap_permits) THEN RAISE EXCEPTION 'existing bootstrap permits require reviewed network migration'; END IF;
          END LOOP;
        END $b$;
        ALTER TABLE platform.installation_egress_policy_head ADD COLUMN allowed_private_networks text[] NOT NULL DEFAULT ARRAY[]::text[];
        ALTER TABLE platform.installation_egress_policy_history ADD COLUMN allowed_private_networks text[] NOT NULL;
        ALTER TABLE platform.installation_egress_policy_history ADD COLUMN profile_hash bytea NOT NULL CHECK(octet_length(profile_hash)=32);
        CREATE FUNCTION platform.replace_installation_egress_policy_with_networks(p_origins text[],p_networks text[],p_correlation uuid,p_expected bigint)
        RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_revision bigint; v_text text; v_network cidr;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'egress policy requires read committed'; END IF;
          IF p_origins IS NULL OR p_networks IS NULL OR cardinality(p_origins)>1024 OR cardinality(p_networks)>256
            OR array_position(p_origins,NULL) IS NOT NULL OR array_position(p_networks,NULL) IS NOT NULL OR p_correlation IS NULL OR p_expected IS NULL OR p_expected<0
            OR (SELECT count(DISTINCT o) FROM unnest(p_origins) o)<>cardinality(p_origins)
            OR (SELECT count(DISTINCT n) FROM unnest(p_networks) n)<>cardinality(p_networks)
            OR EXISTS(SELECT FROM unnest(p_origins) o WHERE NOT platform.is_canonical_installation_origin(o)) THEN RAISE EXCEPTION 'invalid egress policy'; END IF;
          FOREACH v_text IN ARRAY p_networks LOOP
            BEGIN v_network:=v_text::cidr; EXCEPTION WHEN invalid_text_representation THEN RAISE EXCEPTION 'invalid egress network'; END;
            IF v_network::text<>v_text OR NOT (v_network <<= '10.0.0.0/8'::cidr OR v_network <<= '172.16.0.0/12'::cidr OR
              v_network <<= '192.168.0.0/16'::cidr OR v_network <<= 'fc00::/7'::cidr) THEN RAISE EXCEPTION 'invalid egress network'; END IF;
          END LOOP;
          SELECT h.revision INTO v_revision FROM platform.installation_egress_policy_head h WHERE h.singleton FOR UPDATE;
          IF NOT FOUND OR v_revision<>p_expected THEN RAISE EXCEPTION 'egress policy revision conflict'; END IF;
          v_revision:=v_revision+1;
          UPDATE platform.installation_egress_policy_head SET revision=v_revision,allowed_origins=p_origins,allowed_private_networks=p_networks WHERE singleton;
          INSERT INTO platform.installation_egress_policy_history(revision,actor_role,correlation_id,allowed_origins,content_hash,allowed_private_networks,profile_hash)
            VALUES(v_revision,session_user,p_correlation,p_origins,sha256(convert_to(array_to_json(p_origins)::text,'UTF8')),p_networks,
              sha256(convert_to(json_build_object('origins',p_origins,'privateNetworks',p_networks)::text,'UTF8')));
          RETURN v_revision;
        END $f$;
        REVOKE ALL ON FUNCTION platform.replace_installation_egress_policy_with_networks(text[],text[],uuid,bigint) FROM PUBLIC;
        CREATE OR REPLACE FUNCTION platform.replace_installation_egress_policy(p_origins text[],p_correlation uuid,p_expected bigint)
        RETURNS bigint LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog AS $f$
          SELECT platform.replace_installation_egress_policy_with_networks(p_origins,ARRAY[]::text[],p_correlation,p_expected)
        $f$;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'egress network downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_egress_policy_head,platform.installation_egress_policy_history IN ACCESS EXCLUSIVE MODE;
        DO $b$ BEGIN IF EXISTS(SELECT FROM platform.installation_egress_policy_history) THEN RAISE EXCEPTION 'egress policy history exists; use a forward fix'; END IF; END $b$;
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
        DROP FUNCTION platform.replace_installation_egress_policy_with_networks(text[],text[],uuid,bigint);
        ALTER TABLE platform.installation_egress_policy_history DROP COLUMN profile_hash,DROP COLUMN allowed_private_networks;
        ALTER TABLE platform.installation_egress_policy_head DROP COLUMN allowed_private_networks;
        """);
}
