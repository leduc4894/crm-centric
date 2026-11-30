using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261130910000_GenerationVaultIdentity")]
public sealed class GenerationVaultIdentity : Migration
{
    protected override void Up(MigrationBuilder m)
    {
        m.Sql("""
            CREATE FUNCTION platform.generation_vault_matches(t uuid,i uuid,a bigint,g uuid,c uuid,pin text)
            RETURNS boolean LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $f$
            DECLARE source text;
            BEGIN
              IF t IS DISTINCT FROM nullif(current_setting('crm.tenant_id',true),'')::uuid THEN RETURN false; END IF;
              SELECT x.vault_provider_pin INTO source FROM platform.installation_credential_intents x
                WHERE x.tenant_id=t AND x.installation_id=i AND x.generation_id=g AND x.approval_revision=a
                  AND x.operation_id=c AND x.purpose='challenge' FOR SHARE;
              IF source IS NULL OR (pin IS NOT NULL AND pin<>source) THEN RETURN false; END IF;
              RETURN NOT EXISTS(SELECT FROM platform.installation_issuer_provision_intents x WHERE x.tenant_id=t
                AND (x.challenge_operation_id=c OR (x.installation_id=i AND x.generation_id=g))
                AND ((x.installation_id,x.approval_revision,x.generation_id,x.challenge_operation_id) IS DISTINCT FROM (i,a,g,c)
                  OR ((x.state<>'prepared' OR x.vault_provider_pin IS NOT NULL) AND x.vault_provider_pin IS DISTINCT FROM source)));
            END $f$;
            REVOKE ALL ON FUNCTION platform.generation_vault_matches(uuid,uuid,bigint,uuid,uuid,text) FROM PUBLIC;

            CREATE FUNCTION platform.verify_issuer_generation_vault() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $f$
            BEGIN
              IF NEW.state<>'prepared' OR NEW.vault_provider_pin IS NOT NULL THEN
                IF NEW.vault_provider_pin IS NULL OR
                  (TG_OP='UPDATE' AND NEW.state IS DISTINCT FROM OLD.state AND
                    nullif(current_setting('crm.issuer_vault_pin',true),'') IS DISTINCT FROM NEW.vault_provider_pin)
                  OR NOT platform.generation_vault_matches(NEW.tenant_id,NEW.installation_id,
                  NEW.approval_revision,NEW.generation_id,NEW.challenge_operation_id,NEW.vault_provider_pin) THEN
                  RAISE EXCEPTION 'issuer generation vault identity mismatch' USING ERRCODE='23514',CONSTRAINT='issuer_generation_vault_pin';
                END IF;
              END IF;
              RETURN NEW;
            END $f$;
            REVOKE ALL ON FUNCTION platform.verify_issuer_generation_vault() FROM PUBLIC;
            -- PostgreSQL runs same-kind triggers alphabetically; the writer pin is assigned first.
            CREATE TRIGGER verify_issuer_generation_vault BEFORE INSERT OR UPDATE OF state,vault_provider_pin,tenant_id,
              installation_id,generation_id,approval_revision,challenge_operation_id ON platform.installation_issuer_provision_intents
              FOR EACH ROW EXECUTE FUNCTION platform.verify_issuer_generation_vault();
            ALTER TABLE platform.installation_issuer_provision_intents ENABLE ALWAYS TRIGGER verify_issuer_generation_vault;
            """);
        Guards(m,true);
    }

    private static void Guards(MigrationBuilder m,bool up)
    {
        Patch("platform.get_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,text)",
            "IF NOT FOUND OR c.state<>'stored' OR c.vault_version<>1 THEN RETURN; END IF;",
            "IF NOT platform.generation_vault_matches(t,installation,c.approval_revision,c.generation_id,c.operation_id,NULL) THEN RETURN; END IF;");
        Patch("platform.finish_issuer_preparation(uuid,uuid,uuid,bigint,text,text,text[])",
            "IF NOT FOUND OR c.state<>'stored' OR c.vault_version<>1 THEN RETURN false; END IF;",
            "IF NOT platform.generation_vault_matches(t,installation,c.approval_revision,c.generation_id,c.operation_id,NULL) THEN RETURN false; END IF;");
        Patch("platform.confirm_bound_issuer_preparation(uuid,uuid,uuid,bigint,bytea,uuid[],uuid)",
            "IF NOT FOUND OR challenge.state<>'stored' OR challenge.vault_version<>1 OR challenge.approval_revision<>binding.approval_revision THEN RETURN false; END IF;",
            "IF NOT platform.generation_vault_matches(t,installation,challenge.approval_revision,challenge.generation_id,challenge.operation_id,NULL) THEN RETURN false; END IF;");
        Patch("platform.next_preparation_retirement(uuid,uuid,bigint)",
            "AND x.preparation_cancellation AND x.state='pending' FOR UPDATE OF i,x;\n  IF NOT FOUND THEN RETURN; END IF;", """
            IF NOT platform.generation_vault_matches(t,installation,d.approval_revision,d.generation_id,d.credential,NULL) THEN
              RETURN QUERY SELECT d.operation_id,d.correlation_id,d.generation_id,NULL::uuid,NULL::text,NULL::text,
                'generation_vault_remediation'::text,NULL::text,NULL::text,NULL::text;
              RETURN;
            END IF;
            """);
        Patch("platform.record_preparation_retirement(uuid,uuid,bigint,uuid,uuid,uuid,text,text,text)",
            "SELECT * INTO v FROM platform.next_preparation_retirement(t,installation,revision);",
            "IF NOT FOUND OR v.effect IS NULL THEN RETURN false; END IF;");

        void Patch(string signature,string anchor,string addition)
        {
            var expanded=anchor+"\n  "+addition;
            var (before,after)=up ? (anchor,expanded) : (expanded,anchor);
            m.Sql($$"""
                DO $patch$ DECLARE definition text; BEGIN
                  definition:=pg_get_functiondef('{{signature}}'::regprocedure);
                  IF cardinality(string_to_array(definition,$before${{before}}$before$))<>2 THEN RAISE EXCEPTION 'unexpected generation guard %','{{signature}}'; END IF;
                  EXECUTE replace(definition,$before${{before}}$before$,$after${{after}}$after$);
                END $patch$;
                """);
        }
    }

    protected override void Down(MigrationBuilder m)
    {
        m.Sql("""
            LOCK TABLE platform.installation_issuer_provision_intents IN ACCESS EXCLUSIVE MODE;
            DO $guard$ DECLARE t record; BEGIN
              IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'generation guard downgrade requires read committed'; END IF;
              FOR t IN SELECT id FROM platform.tenants LOOP
                PERFORM set_config('crm.tenant_id',t.id::text,true);
                IF EXISTS(SELECT FROM platform.installation_issuer_provision_intents) THEN RAISE EXCEPTION 'issuer generation history exists; use a forward fix'; END IF;
              END LOOP;
            END $guard$;
            """);
        Guards(m,false);
        m.Sql("""
            DROP TRIGGER verify_issuer_generation_vault ON platform.installation_issuer_provision_intents;
            DROP FUNCTION platform.verify_issuer_generation_vault();
            DROP FUNCTION platform.generation_vault_matches(uuid,uuid,bigint,uuid,uuid,text);
            """);
    }
}
