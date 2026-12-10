using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201026000_DiscoveryPublication")]
public sealed class DiscoveryPublication : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        ALTER TABLE integration.discovery_work ADD COLUMN verified_origin text, ADD COLUMN anchor_revision bigint;
        CREATE FUNCTION platform.discovery_anchors(origin text)
        RETURNS TABLE(module_id text,key_id text,public_key bytea,revision bigint)
        LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog AS $f$
            SELECT a.module_id,a.key_id,a.public_key,a.revision FROM integration.publisher_anchors a
                WHERE NOT a.revoked AND origin=ANY(a.allowed_origins)
        $f$;
        CREATE FUNCTION platform.reject_install_discovery(t uuid,i uuid,v bigint,lease uuid,reason text,c uuid,retry boolean)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE job integration.discovery_work;
        BEGIN
            IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RETURN 'INSTALLATION_FORBIDDEN'; END IF;
            PERFORM FROM integration.installations WHERE tenant_id=t AND id=i AND revision=v AND state='discovered' FOR UPDATE;
            IF NOT FOUND THEN RETURN 'INSTALLATION_STALE'; END IF;
            SELECT * INTO job FROM integration.discovery_work WHERE tenant_id=t AND installation_id=i AND
                status='pending' AND lease_id=lease AND lease_until>clock_timestamp() FOR UPDATE;
            IF NOT FOUND THEN RETURN 'INSTALLATION_STALE'; END IF;
            IF retry AND job.attempts<5 AND job.deadline>clock_timestamp() THEN
                UPDATE integration.discovery_work SET lease_id=NULL,lease_until=least(deadline,clock_timestamp()+interval '5 seconds')
                    WHERE tenant_id=t AND installation_id=i;
                RETURN 'DISCOVERY_RETRY_PENDING';
            END IF;
            IF retry THEN reason := 'DISCOVERY_RETRIES_EXHAUSTED'; END IF;
            PERFORM platform.fail_install_discovery(t,i,v,reason,c::text);
            RETURN reason;
        END $f$;
        CREATE FUNCTION platform.publish_install_discovery(t uuid,i uuid,v bigint,lease uuid,m bytea,bundle jsonb,
            module text,k text,fp bytea,anchor_version bigint,origin text,source text,sidecar bytea,c uuid)
        RETURNS text LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE outcome text;
        BEGIN
            IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RETURN 'INSTALLATION_FORBIDDEN'; END IF;
            PERFORM FROM integration.publisher_anchors WHERE module_id=module AND key_id=k AND fingerprint=fp
                AND revision=anchor_version AND NOT revoked AND origin=ANY(allowed_origins) FOR UPDATE;
            IF NOT FOUND THEN RETURN 'PUBLISHER_TRUST_UNAVAILABLE'; END IF;
            PERFORM FROM integration.installations WHERE tenant_id=t AND id=i AND revision=v AND state='discovered' FOR UPDATE;
            IF NOT FOUND THEN RETURN 'INSTALLATION_STALE'; END IF;
            PERFORM FROM integration.discovery_work WHERE tenant_id=t AND installation_id=i AND status='pending'
                AND lease_id=lease AND lease_until>clock_timestamp() FOR UPDATE;
            IF NOT FOUND THEN RETURN 'INSTALLATION_STALE'; END IF;
            outcome := platform.finish_install_discovery(t,i,v,m,bundle,module,k,fp,source,sidecar,c);
            IF outcome='INSTALLATION_STAGED' THEN
                UPDATE integration.discovery_work SET verified_origin=origin,anchor_revision=anchor_version
                    WHERE tenant_id=t AND installation_id=i;
            END IF;
            RETURN outcome;
        END $f$;
        REVOKE ALL ON FUNCTION platform.discovery_anchors(text),
            platform.reject_install_discovery(uuid,uuid,bigint,uuid,text,uuid,boolean),
            platform.publish_install_discovery(uuid,uuid,bigint,uuid,bytea,jsonb,text,text,bytea,bigint,text,text,bytea,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.discovery_work IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.discovery_work NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN
            IF EXISTS(SELECT FROM integration.discovery_work WHERE attempts>0) THEN RAISE EXCEPTION 'retain discovery evidence'; END IF;
        END $f$;
        ALTER TABLE integration.discovery_work FORCE ROW LEVEL SECURITY;
        DROP FUNCTION platform.discovery_anchors(text),
            platform.reject_install_discovery(uuid,uuid,bigint,uuid,text,uuid,boolean),
            platform.publish_install_discovery(uuid,uuid,bigint,uuid,bytea,jsonb,text,text,bytea,bigint,text,text,bytea,uuid);
        ALTER TABLE integration.discovery_work DROP COLUMN verified_origin,DROP COLUMN anchor_revision;
        """);
}
