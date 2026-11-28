using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261128040000_InstallationAcceptanceAudit")]
public sealed class InstallationAcceptanceAudit : Migration
{
    private const string PreviousActions = "'tenant.created','membership.updated','invite.created','invite.revoked','invite.accepted','contact.created','contact.updated','contact.deleted','tag.created','custom_field.created'";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK (action IN ({{PreviousActions}},'installation.accepted'));
        CREATE FUNCTION platform.audit_installation_acceptance() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN
            INSERT INTO audit.entries(id,tenant_id,actor_issuer,actor_subject,action,target_id,summary,correlation_id)
                VALUES(gen_random_uuid(),NEW.tenant_id,NEW.actor_issuer,NEW.actor_subject,
                       'installation.accepted',NEW.id,'Installation request accepted',NEW.correlation_id::text);
            RETURN NEW;
        END $f$;
        REVOKE ALL ON FUNCTION platform.audit_installation_acceptance() FROM PUBLIC;
        CREATE TRIGGER audit_installation_acceptance AFTER INSERT ON platform.installations
            FOR EACH ROW EXECUTE FUNCTION platform.audit_installation_acceptance();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($$"""
        DO $body$ BEGIN
            IF current_setting('transaction_isolation') <> 'read committed' THEN
                RAISE EXCEPTION 'installation audit downgrade requires read committed isolation';
            END IF;
        END $body$;
        LOCK TABLE platform.installations, platform.installation_work, audit.entries IN ACCESS EXCLUSIVE MODE;
        DO $body$ DECLARE tenant_row record; BEGIN
            FOR tenant_row IN SELECT id FROM platform.tenants LOOP
                PERFORM set_config('crm.tenant_id',tenant_row.id::text,true);
                IF EXISTS(SELECT FROM platform.installations) OR EXISTS(SELECT FROM platform.installation_work)
                    OR EXISTS(SELECT FROM audit.entries WHERE action='installation.accepted') THEN
                    RAISE EXCEPTION 'installation audit exists; back up and use a forward fix';
                END IF;
            END LOOP;
        END $body$;
        DROP TRIGGER audit_installation_acceptance ON platform.installations;
        DROP FUNCTION platform.audit_installation_acceptance();
        ALTER TABLE audit.entries DROP CONSTRAINT entries_action_check;
        ALTER TABLE audit.entries ADD CONSTRAINT entries_action_check CHECK (action IN ({{PreviousActions}}));
        """);
}
