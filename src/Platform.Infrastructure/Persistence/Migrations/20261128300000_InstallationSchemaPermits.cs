using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// The SQL function is intentionally ungranted: only a trusted caller that has
// just verified the signed manifest may supply the exact target hash and origin.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128300000_InstallationSchemaPermits")]
public sealed class InstallationSchemaPermits : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.installation_schema_permits (
          tenant_id uuid NOT NULL,id uuid NOT NULL,work_id uuid NOT NULL,claim_token bigint NOT NULL,
          origin text NOT NULL,target_hash bytea NOT NULL CHECK(octet_length(target_hash)=32),manifest_hash text NOT NULL,
          trust_revision bigint NOT NULL,policy_revision bigint NOT NULL,correlation_id uuid NOT NULL,
          nonce_hash bytea NOT NULL CHECK(octet_length(nonce_hash)=32),issued_at timestamptz NOT NULL,expires_at timestamptz NOT NULL,
          PRIMARY KEY(tenant_id,id),FOREIGN KEY(tenant_id,work_id) REFERENCES platform.installation_work(tenant_id,id) ON DELETE RESTRICT,
          FOREIGN KEY(policy_revision) REFERENCES platform.installation_egress_policy_history(revision) ON DELETE RESTRICT,
          CHECK(expires_at>issued_at AND expires_at<=issued_at+interval '5 seconds')
        );
        ALTER TABLE platform.installation_schema_permits ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_schema_permits FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_schema_permits_tenant ON platform.installation_schema_permits
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_schema_permits FROM PUBLIC;
        CREATE FUNCTION platform.issue_installation_schema_permit(p_tenant uuid,p_work uuid,p_token bigint,p_origin text,p_target_hash bytea,p_manifest_hash text,p_trust bigint,p_correlation uuid,p_nonce_hash bytea)
        RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_hash text; v_trust bigint; v_policy bigint; v_origins text[]; v_now timestamptz; v_id uuid;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'schema permit requires read committed'; END IF;
          IF p_tenant IS NULL OR p_work IS NULL OR p_token IS NULL OR p_origin IS NULL OR p_target_hash IS NULL OR octet_length(p_target_hash)<>32
            OR p_manifest_hash IS NULL OR p_trust IS NULL OR p_correlation IS NULL OR p_nonce_hash IS NULL OR octet_length(p_nonce_hash)<>32
            OR NOT platform.bootstrap_sensitive_logging_safe() THEN RETURN NULL; END IF;
          SELECT c.manifest_hash,c.trust_revision INTO v_hash,v_trust FROM platform.get_installation_schema_candidate(p_tenant,p_work,p_token) c;
          IF NOT FOUND OR v_hash<>p_manifest_hash OR v_trust<>p_trust THEN RETURN NULL; END IF;
          SELECT h.revision,h.allowed_origins INTO v_policy,v_origins FROM platform.installation_egress_policy_head h WHERE h.singleton AND h.allowed_origins IS NOT NULL;
          IF NOT FOUND OR NOT (p_origin=ANY(v_origins)) THEN RETURN NULL; END IF;
          v_id:=gen_random_uuid(); v_now:=clock_timestamp();
          INSERT INTO platform.installation_schema_permits(tenant_id,id,work_id,claim_token,origin,target_hash,manifest_hash,trust_revision,policy_revision,correlation_id,nonce_hash,issued_at,expires_at)
            VALUES(p_tenant,v_id,p_work,p_token,p_origin,p_target_hash,p_manifest_hash,p_trust,v_policy,p_correlation,p_nonce_hash,v_now,v_now+interval '5 seconds');
          RETURN v_id;
        END $f$;
        REVOKE ALL ON FUNCTION platform.issue_installation_schema_permit(uuid,uuid,bigint,text,bytea,text,bigint,uuid,bytea) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'schema permit downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_schema_permits IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_schema_permits) THEN RAISE EXCEPTION 'schema permits exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.issue_installation_schema_permit(uuid,uuid,bigint,text,bytea,text,bigint,uuid,bytea);
        DROP TABLE platform.installation_schema_permits;
        """);
}
