using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Unregistered and ungranted: the caller must enforce the returned networks
// on every DNS answer, commit consumption, and pin the socket before any use.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128200000_InstallationBootstrapPolicyBinding")]
public sealed class InstallationBootstrapPolicyBinding : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.consume_installation_bootstrap_with_policy(p_tenant uuid,p_permit uuid,p_work uuid,p_token bigint,p_kind text,p_destination text,p_correlation uuid)
        RETURNS TABLE(remaining_micros bigint,private_networks text[]) LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_remaining bigint; v_networks text[]; v_expiry timestamptz;
        BEGIN
          v_remaining:=platform.consume_installation_bootstrap_with_lifetime(p_tenant,p_permit,p_work,p_token,p_kind,p_destination,p_correlation);
          IF v_remaining IS NULL OR v_remaining<=0 THEN RETURN; END IF;
          SELECT h.allowed_private_networks,p.expires_at INTO v_networks,v_expiry
            FROM platform.installation_bootstrap_permits p JOIN platform.installation_egress_policy_history h ON h.revision=p.policy_revision
           WHERE p.tenant_id=p_tenant AND p.id=p_permit AND h.profile_hash=sha256(convert_to(json_build_object('origins',h.allowed_origins,'privateNetworks',h.allowed_private_networks)::text,'UTF8'));
          IF NOT FOUND OR v_networks IS NULL THEN RETURN; END IF;
          v_remaining:=LEAST(v_remaining,floor(extract(epoch FROM (v_expiry-clock_timestamp()))*1000000)::bigint);
          IF v_remaining<=0 OR v_remaining>5000000 THEN RETURN; END IF;
          RETURN QUERY SELECT v_remaining,v_networks;
        END $f$;
        REVOKE ALL ON FUNCTION platform.consume_installation_bootstrap_with_policy(uuid,uuid,uuid,bigint,text,text,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("DROP FUNCTION platform.consume_installation_bootstrap_with_policy(uuid,uuid,uuid,bigint,text,text,uuid);");
}
