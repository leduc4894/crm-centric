using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128030000_InstallationAcceptance")]
public sealed class InstallationAcceptance : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE FUNCTION platform.accept_installation(t uuid, iss text, sub text, idem uuid, url text, correlation uuid)
        RETURNS TABLE(receipt_id uuid, receipt_correlation uuid, outcome text)
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE new_id uuid := gen_random_uuid(); existing platform.installations%ROWTYPE;
        BEGIN
            IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid
                OR NOT platform.lock_active_membership(iss,sub,t) OR NOT platform.lock_verified_staff(iss,sub)
                OR NOT EXISTS (SELECT FROM platform.memberships m WHERE m.tenant_id=t AND m.issuer=iss
                    AND m.subject=sub AND m.status='active' AND m.role IN ('owner','admin')) THEN
                RAISE insufficient_privilege;
            END IF;
            IF idem IS NULL OR correlation IS NULL OR url IS NULL OR length(url) NOT BETWEEN 1 AND 4096 THEN
                RAISE invalid_parameter_value;
            END IF;
            INSERT INTO platform.installations(tenant_id,id,manifest_url,actor_issuer,actor_subject,idempotency_key,request_hash,correlation_id)
                VALUES(t,new_id,url,iss,sub,idem,sha256(convert_to(url,'UTF8')),correlation)
                ON CONFLICT (tenant_id,actor_issuer,actor_subject,idempotency_key) DO NOTHING;
            IF FOUND THEN
                INSERT INTO platform.installation_work(tenant_id,id,installation_id) VALUES(t,gen_random_uuid(),new_id);
                RETURN QUERY SELECT new_id,correlation,'accepted'::text;
                RETURN;
            END IF;
            SELECT * INTO existing FROM platform.installations i
                WHERE i.tenant_id=t AND i.actor_issuer=iss AND i.actor_subject=sub AND i.idempotency_key=idem;
            IF NOT FOUND THEN RAISE EXCEPTION 'idempotency lookup unavailable'; END IF;
            IF existing.manifest_url <> url OR existing.request_hash <> sha256(convert_to(url,'UTF8')) THEN
                RETURN QUERY SELECT existing.id,existing.correlation_id,'conflict'::text;
                RETURN;
            END IF;
            RETURN QUERY SELECT existing.id,existing.correlation_id,'accepted'::text;
        END $f$;
        REVOKE ALL ON FUNCTION platform.accept_installation(uuid,text,text,uuid,text,uuid) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $body$ BEGIN
            IF current_setting('transaction_isolation') <> 'read committed' THEN
                RAISE EXCEPTION 'installation acceptance downgrade requires read committed isolation';
            END IF;
        END $body$;
        LOCK TABLE platform.installations, platform.installation_work IN ACCESS EXCLUSIVE MODE;
        DO $body$ DECLARE tenant_row record; BEGIN
            FOR tenant_row IN SELECT id FROM platform.tenants LOOP
                PERFORM set_config('crm.tenant_id',tenant_row.id::text,true);
                IF EXISTS(SELECT FROM platform.installations) OR EXISTS(SELECT FROM platform.installation_work) THEN
                    RAISE EXCEPTION 'installation data exists; back up and use a forward fix';
                END IF;
            END LOOP;
        END $body$;
        DROP FUNCTION platform.accept_installation(uuid,text,text,uuid,text,uuid);
        """);
}
