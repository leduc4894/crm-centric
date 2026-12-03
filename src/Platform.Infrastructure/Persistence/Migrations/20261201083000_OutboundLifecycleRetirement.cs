using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201083000_OutboundLifecycleRetirement")]
public sealed class OutboundLifecycleRetirement : Migration
{
    protected override void Up(MigrationBuilder migrations)
    {
        migrations.Sql("""
        CREATE FUNCTION integration.fence_outbound_enrollment() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE lifecycle text; prior integration.credential_bindings;
        BEGIN
            SELECT state INTO lifecycle FROM integration.installations WHERE tenant_id=NEW.tenant_id AND id=NEW.installation_id FOR SHARE;
            PERFORM pg_advisory_xact_lock(hashtextextended(NEW.tenant_id::text||NEW.id::text,0));
            SELECT b.* INTO prior FROM integration.credential_bindings b WHERE (b.tenant_id,b.operation_id)=(NEW.tenant_id,NEW.id) FOR SHARE;
            IF lifecycle IN ('disabled','uninstalled') OR (FOUND AND
                (prior.installation_id<>NEW.installation_id OR prior.direction<>'outbound' OR prior.revoked_at IS NOT NULL
                OR prior.status='revoked' OR prior.expires_at IS NOT NULL)) THEN
                RAISE EXCEPTION 'OUTBOUND_ENROLLMENT_INVALID' USING ERRCODE='23514'; END IF;
            RETURN NEW;
        END $f$;
        CREATE TRIGGER fence_outbound_enrollment BEFORE INSERT ON integration.outbound_registrations
            FOR EACH ROW EXECUTE FUNCTION integration.fence_outbound_enrollment();
        CREATE FUNCTION integration.retire_disabled_registration() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            INSERT INTO integration.outbound_retirements(tenant_id,installation_id,registration_id)
                VALUES(NEW.tenant_id,NEW.installation_id,NEW.id) ON CONFLICT(registration_id) DO NOTHING;
            RETURN NULL;
        END $f$;
        CREATE TRIGGER retire_disabled_registration AFTER INSERT OR UPDATE OF disabled ON integration.outbound_registrations
            FOR EACH ROW WHEN(NEW.disabled) EXECUTE FUNCTION integration.retire_disabled_registration();
        CREATE FUNCTION integration.retire_installation_registrations() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            UPDATE integration.outbound_registrations SET disabled=true WHERE tenant_id=NEW.tenant_id AND installation_id=NEW.id AND NOT disabled;
            RETURN NULL;
        END $f$;
        CREATE TRIGGER retire_installation_registrations AFTER UPDATE OF state ON integration.installations
            FOR EACH ROW WHEN(NEW.state IN ('disabled','uninstalled')) EXECUTE FUNCTION integration.retire_installation_registrations();
        CREATE OR REPLACE FUNCTION integration.request_outbound_retirement() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            UPDATE integration.outbound_registrations SET disabled=true
                WHERE (tenant_id,installation_id,id)=(NEW.tenant_id,NEW.installation_id,NEW.operation_id) AND NOT disabled;
            RETURN NULL;
        END $f$;
        REVOKE ALL ON FUNCTION integration.fence_outbound_enrollment(),integration.retire_disabled_registration(),
            integration.retire_installation_registrations() FROM PUBLIC;
        ALTER TABLE integration.outbound_registrations NO FORCE ROW LEVEL SECURITY;
        DO $f$ DECLARE t uuid; prev text:=current_setting('crm.tenant_id',true);
        BEGIN
            FOR t IN SELECT DISTINCT tenant_id FROM integration.outbound_registrations LOOP
                PERFORM set_config('crm.tenant_id',t::text,true);
                UPDATE integration.outbound_registrations r SET disabled=true
                WHERE r.tenant_id=t AND (r.disabled OR EXISTS(SELECT FROM integration.outbound_retirements q WHERE q.registration_id=r.id)
                    OR EXISTS(SELECT FROM integration.installations x WHERE (x.tenant_id,x.id)=(t,r.installation_id) AND x.state IN('disabled','uninstalled'))
                    OR EXISTS(SELECT FROM audit.entries a WHERE (a.tenant_id,a.target_id)=(t,r.installation_id) AND a.action IN('installation.disabled','installation.uninstalled')));
            END LOOP;
            PERFORM set_config('crm.tenant_id',coalesce(prev,''),true);
        END $f$;
        ALTER TABLE integration.outbound_registrations FORCE ROW LEVEL SECURITY;
        """);
        migrations.Sql(Candidate(true));
        migrations.Sql(ReadBindings(true));
    }

    // Preserve the existing read policy while taking the binding lock before
    // outbound eligibility locks the corresponding registration.
    private static string ReadBindings(bool bindingFirst)
    {
        var all = LiveInstallationAuthority.Reads(true, true, outbound: true);
        var start = all.IndexOf("CREATE OR REPLACE FUNCTION platform.eligible_secret", StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException("OUTBOUND_READ_MIGRATION_INVALID");
        var end = all.IndexOf("CREATE OR REPLACE FUNCTION platform.inbound_binding", start, StringComparison.Ordinal);
        if (end < 0) throw new InvalidOperationException("OUTBOUND_READ_MIGRATION_INVALID");
        var reads = all[start..end];
        if (!bindingFirst) return reads;
        const string locking = "PERFORM FROM integration.credential_bindings b WHERE b.tenant_id=t AND b.installation_id=i AND b.reference_id=r FOR SHARE OF b; IF NOT FOUND THEN RETURN; END IF; ";
        const string eligible = "RETURN QUERY SELECT b.direction,b.operation_id,b.payload_mac";
        const string metadata = "RETURN QUERY SELECT b.reference_id,b.direction,b.key_id,";
        if (!reads.Contains(eligible, StringComparison.Ordinal) || !reads.Contains(metadata, StringComparison.Ordinal))
            throw new InvalidOperationException("OUTBOUND_READ_MIGRATION_INVALID");
        return reads.Replace(eligible, locking + eligible, StringComparison.Ordinal)
            .Replace(metadata, locking + metadata, StringComparison.Ordinal);
    }

    private static string Candidate(bool bindingFirst) => $$"""
        CREATE OR REPLACE FUNCTION integration.outbound_candidate(t uuid,i uuid,op uuid)
        RETURNS TABLE(reference_id uuid,payload_mac bytea,installation_revision bigint,issuer_url text,receiver_origin text,prior_registration uuid)
        LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE p text;
        BEGIN
            SELECT r.purpose INTO p FROM integration.outbound_registrations r WHERE (r.tenant_id,r.installation_id,r.id)=(t,i,op);
            IF NOT FOUND OR NOT integration.outbound_verifier_authorized(t,i,p) THEN RETURN; END IF;
            IF NOT integration.live_installation_authority(t,i) THEN RETURN; END IF;
            PERFORM pg_advisory_xact_lock(hashtextextended(t::text||i::text||p,1));
            {{(bindingFirst ? "PERFORM FROM integration.credential_bindings b WHERE (b.tenant_id,b.installation_id,b.operation_id)=(t,i,op) FOR UPDATE; IF NOT FOUND THEN RETURN; END IF;" : "")}}
            RETURN QUERY SELECT b.reference_id,b.payload_mac,x.revision,iss.issuer,j.origin,prior.id
            FROM integration.outbound_registrations r
            JOIN integration.outbound_issuers iss ON iss.id=r.issuer_id AND iss.enabled
            JOIN integration.installations x ON (x.tenant_id,x.id)=(r.tenant_id,r.installation_id)
            JOIN integration.installation_challenges j ON (j.tenant_id,j.installation_id,j.operation_id)=(x.tenant_id,x.id,x.active_proof_operation)
            JOIN integration.manifest_snapshots s ON (s.tenant_id,s.installation_id,s.manifest_hash)=(x.tenant_id,x.id,x.approved_hash)
            JOIN integration.credential_bindings b ON (b.tenant_id,b.installation_id,b.operation_id)=(r.tenant_id,r.installation_id,r.id)
            LEFT JOIN LATERAL (
                SELECT old.id,ob.reference_id FROM integration.outbound_registrations old JOIN integration.outbound_proofs proof
                ON (proof.tenant_id,proof.installation_id,proof.registration_id)=(old.tenant_id,old.installation_id,old.id)
                JOIN integration.credential_bindings ob ON ob.reference_id=proof.reference_id
                WHERE (old.tenant_id,old.installation_id,old.purpose)=(t,i,p) AND proof.verified_at IS NOT NULL
                    AND ob.status='active' AND ob.revoked_at IS NULL AND ob.expires_at IS NULL FOR SHARE OF ob
            ) prior ON true
            WHERE (r.tenant_id,r.installation_id,r.id)=(t,i,op) AND NOT r.disabled AND b.direction='outbound'
              AND b.status IN('pending','reconcile') AND b.revoked_at IS NULL AND b.predecessor IS NOT DISTINCT FROM prior.reference_id
              AND (b.lease_until IS NULL OR b.lease_until<=clock_timestamp())
              AND NOT EXISTS(SELECT FROM integration.outbound_registrations newer WHERE
                (newer.tenant_id,newer.installation_id,newer.purpose)=(t,i,p) AND newer.revision>r.revision)
              AND integration.outbound_grants_match(r.scopes,r.purpose,s.manifest,x.granted_scopes)
              FOR SHARE OF iss,r FOR UPDATE OF b;
        END $f$;
        """;

    protected override void Down(MigrationBuilder migrations)
    {
        migrations.Sql("""
        LOCK TABLE integration.outbound_issuers IN ACCESS EXCLUSIVE MODE;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.outbound_issuers) THEN
            RAISE EXCEPTION 'OUTBOUND_ENROLLMENT_ROLLBACK_FENCED' USING ERRCODE='23514'; END IF; END $f$;
        DROP TRIGGER fence_outbound_enrollment ON integration.outbound_registrations;
        DROP TRIGGER retire_disabled_registration ON integration.outbound_registrations;
        DROP TRIGGER retire_installation_registrations ON integration.installations;
        DROP FUNCTION integration.fence_outbound_enrollment(),integration.retire_disabled_registration(),integration.retire_installation_registrations();
        CREATE OR REPLACE FUNCTION integration.request_outbound_retirement() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        BEGIN
            INSERT INTO integration.outbound_retirements(tenant_id,installation_id,registration_id)
                SELECT r.tenant_id,r.installation_id,r.id FROM integration.outbound_registrations r
                WHERE (r.tenant_id,r.installation_id,r.id)=(NEW.tenant_id,NEW.installation_id,NEW.operation_id)
                ON CONFLICT(registration_id) DO NOTHING;
            RETURN NULL;
        END $f$;
        """);
        migrations.Sql(Candidate(false));
        migrations.Sql(ReadBindings(false));
    }
}
