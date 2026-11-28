using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// Issuance foundation only. No production grants, permit consumption, DNS/IP
// enforcement or socket integration exists here; an issued row is not authority.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128140000_InstallationBootstrapPermits")]
public sealed class InstallationBootstrapPermits : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE platform.installation_egress_policy_head (
          singleton boolean PRIMARY KEY DEFAULT true CHECK(singleton), revision bigint NOT NULL CHECK(revision>=0), allowed_origins text[],
          CHECK ((revision=0 AND allowed_origins IS NULL) OR (revision>0 AND allowed_origins IS NOT NULL))
        );
        INSERT INTO platform.installation_egress_policy_head(singleton,revision) VALUES(true,0);
        CREATE TABLE platform.installation_egress_policy_history (
          revision bigint PRIMARY KEY, actor_role name NOT NULL, correlation_id uuid NOT NULL, changed_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        CREATE TABLE platform.installation_bootstrap_permits (
          tenant_id uuid NOT NULL,id uuid NOT NULL,work_id uuid NOT NULL,claim_token bigint NOT NULL,kind text NOT NULL CHECK(kind IN ('manifest','sidecar')),
          destination text NOT NULL,policy_revision bigint NOT NULL,correlation_id uuid NOT NULL,issued_at timestamptz NOT NULL,expires_at timestamptz NOT NULL,
          PRIMARY KEY(tenant_id,id),FOREIGN KEY(tenant_id,work_id) REFERENCES platform.installation_work(tenant_id,id) ON DELETE RESTRICT,
          CHECK(expires_at>issued_at AND expires_at<=issued_at+interval '5 seconds')
        );
        ALTER TABLE platform.installation_bootstrap_permits ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.installation_bootstrap_permits FORCE ROW LEVEL SECURITY;
        CREATE POLICY installation_bootstrap_permits_tenant ON platform.installation_bootstrap_permits
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.installation_egress_policy_head,platform.installation_egress_policy_history,platform.installation_bootstrap_permits FROM PUBLIC;
        CREATE FUNCTION platform.replace_installation_egress_policy(p_origins text[],p_correlation uuid,p_expected bigint)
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
        CREATE FUNCTION platform.issue_installation_bootstrap_permit(p_tenant uuid,p_work uuid,p_token bigint,p_kind text,p_destination text,p_correlation uuid)
        RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_installation uuid; v_url text; v_origin text; v_revision bigint; v_allowed text[]; v_now timestamptz; v_id uuid;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'bootstrap permit requires read committed'; END IF;
          IF p_tenant IS NULL OR p_work IS NULL OR p_token IS NULL OR p_kind IS NULL OR p_kind NOT IN ('manifest','sidecar') OR p_destination IS NULL OR p_correlation IS NULL THEN RETURN NULL; END IF;
          IF NOT platform.lock_installation_actor(p_tenant,p_work) THEN RETURN NULL; END IF;
          SELECT h.revision,h.allowed_origins INTO v_revision,v_allowed FROM platform.installation_egress_policy_head h WHERE h.singleton AND h.allowed_origins IS NOT NULL FOR SHARE;
          IF NOT FOUND THEN RETURN NULL; END IF;
          SELECT i.id,i.manifest_url INTO v_installation,v_url FROM platform.installations i JOIN platform.installation_work w
            ON w.tenant_id=i.tenant_id AND w.installation_id=i.id WHERE w.tenant_id=p_tenant AND w.id=p_work AND i.phase='pending_manifest'
              AND i.created_at>clock_timestamp()-interval '24 hours' FOR UPDATE OF i;
          IF NOT FOUND THEN RETURN NULL; END IF;
          PERFORM w.id FROM platform.installation_work w WHERE w.tenant_id=p_tenant AND w.id=p_work AND w.state='leased'
            AND w.claim_token=p_token AND w.lease_until>clock_timestamp() FOR UPDATE;
          IF NOT FOUND THEN RETURN NULL; END IF;
          v_origin:=substring(v_url from '^(https://[^/]+)');
          IF v_origin IS NULL OR NOT (v_origin=ANY(v_allowed)) OR
            (p_kind='manifest' AND p_destination<>v_url) OR (p_kind='sidecar' AND p_destination<>v_url||'.sig.json') THEN RETURN NULL; END IF;
          v_id:=gen_random_uuid(); v_now:=clock_timestamp();
          INSERT INTO platform.installation_bootstrap_permits(tenant_id,id,work_id,claim_token,kind,destination,policy_revision,correlation_id,issued_at,expires_at)
            VALUES(p_tenant,v_id,p_work,p_token,p_kind,p_destination,v_revision,p_correlation,v_now,v_now+interval '5 seconds');
          RETURN v_id;
        END $f$;
        REVOKE ALL ON FUNCTION platform.replace_installation_egress_policy(text[],uuid,bigint),platform.issue_installation_bootstrap_permit(uuid,uuid,bigint,text,text,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'bootstrap permit downgrade requires read committed'; END IF; END $b$;
        LOCK TABLE platform.installation_egress_policy_head,platform.installation_egress_policy_history,platform.installation_bootstrap_permits IN ACCESS EXCLUSIVE MODE;
        DO $b$ DECLARE t record; BEGIN
          IF EXISTS(SELECT FROM platform.installation_egress_policy_history) THEN RAISE EXCEPTION 'egress policy history exists; use a forward fix'; END IF;
          FOR t IN SELECT id FROM platform.tenants LOOP
            PERFORM set_config('crm.tenant_id',t.id::text,true);
            IF EXISTS(SELECT FROM platform.installation_bootstrap_permits) THEN RAISE EXCEPTION 'bootstrap permits exist; use a forward fix'; END IF;
          END LOOP;
        END $b$;
        DROP FUNCTION platform.issue_installation_bootstrap_permit(uuid,uuid,bigint,text,text,uuid);
        DROP FUNCTION platform.replace_installation_egress_policy(text[],uuid,bigint);
        DROP TABLE platform.installation_bootstrap_permits;
        DROP TABLE platform.installation_egress_policy_history;
        DROP TABLE platform.installation_egress_policy_head;
        """);
}
