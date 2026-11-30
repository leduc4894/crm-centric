using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261130900000_PinPreparationVault")]
public sealed class PinPreparationVault : Migration
{
    private const string Next="platform.next_preparation_retirement(uuid,uuid,bigint)";
    private const string Record="platform.record_preparation_retirement(uuid,uuid,bigint,uuid,uuid,uuid,text,text,text)";
    protected override void Up(MigrationBuilder m)
    {
        m.Sql("""
            ALTER TABLE platform.installation_credential_intents ADD COLUMN vault_provider_pin text CHECK(vault_provider_pin ~ '^[a-f0-9]{64}$');
            ALTER TABLE platform.installation_issuer_provision_intents ADD COLUMN vault_provider_pin text CHECK(vault_provider_pin ~ '^[a-f0-9]{64}$');
            ALTER TABLE platform.preparation_retirement_receipts ADD COLUMN vault_provider_pin text CHECK(vault_provider_pin ~ '^[a-f0-9]{64}$');
            ALTER TABLE platform.installation_disable_intents ADD COLUMN retirement_cursor_kind text, ADD COLUMN retirement_cursor_effect uuid;

            CREATE FUNCTION platform.pin_preparation_writer() RETURNS trigger
            LANGUAGE plpgsql SET search_path=pg_catalog,pg_temp AS $f$
            BEGIN
              IF NEW.vault_provider_pin IS DISTINCT FROM OLD.vault_provider_pin THEN RAISE EXCEPTION 'provider identity is immutable'; END IF;
              IF OLD.state='prepared' AND NEW.state IN ('writing','secret_writing') THEN
                NEW.vault_provider_pin:=nullif(current_setting(TG_ARGV[0],true),'');
                IF NEW.vault_provider_pin IS NULL OR NEW.vault_provider_pin !~ '^[a-f0-9]{64}$' THEN
                  RAISE EXCEPTION 'provider identity required' USING ERRCODE='23514';
                END IF;
                IF OLD.vault_provider_pin IS NOT NULL AND OLD.vault_provider_pin<>NEW.vault_provider_pin THEN
                  RAISE EXCEPTION 'provider identity is immutable' USING ERRCODE='23514';
                END IF;
              END IF;
              RETURN NEW;
            END $f$;
            REVOKE ALL ON FUNCTION platform.pin_preparation_writer() FROM PUBLIC;
            CREATE TRIGGER pin_preparation_writer BEFORE UPDATE ON platform.installation_credential_intents FOR EACH ROW
              EXECUTE FUNCTION platform.pin_preparation_writer('crm.challenge_vault_pin');
            CREATE TRIGGER pin_preparation_writer BEFORE UPDATE ON platform.installation_issuer_provision_intents FOR EACH ROW
              EXECUTE FUNCTION platform.pin_preparation_writer('crm.issuer_vault_pin');
            ALTER TABLE platform.installation_credential_intents ENABLE ALWAYS TRIGGER pin_preparation_writer;
            ALTER TABLE platform.installation_issuer_provision_intents ENABLE ALWAYS TRIGGER pin_preparation_writer;
            """);
        Functions(m,true);
    }

    private static void Functions(MigrationBuilder m,bool upgrade)
    {
        var patches=new List<(string Signature,string Old,string New)>();
        Patch("platform.get_installation_credential_intent(uuid,uuid,uuid,bigint,text,text)",
            "AND x.purpose='challenge'","AND x.purpose='challenge' AND (x.state='prepared' OR nullif(current_setting('crm.challenge_vault_pin',true),'') IS NULL OR x.vault_provider_pin=current_setting('crm.challenge_vault_pin',true))");
        Patch("platform.get_installation_issuer_provision_intent(uuid,uuid,uuid,bigint,text,text,text)",
            "AND x.audience=p_audience FOR UPDATE","AND x.audience=p_audience AND (x.state='prepared' OR nullif(current_setting('crm.issuer_vault_pin',true),'') IS NULL OR x.vault_provider_pin=current_setting('crm.issuer_vault_pin',true)) FOR UPDATE");
        Patch(Next,"c.operation_id AS credential,c.binding_fingerprint","c.operation_id AS credential,c.binding_fingerprint,c.vault_provider_pin,x.retirement_cursor_kind,x.retirement_cursor_effect");
        Patch(Next,"RETURN QUERY WITH effects AS","WITH effects AS");
        Patch(Next,"false AS check_client","d.vault_provider_pin AS pin,false AS check_client");
        Patch(Next,"x.binding_fingerprint,x.state IN","x.binding_fingerprint,x.vault_provider_pin,x.state IN");
        Patch(Next,"e.fp,s.step,e.origin,e.realm_name,e.aud","e.fp,s.step,e.origin,e.realm_name,e.aud,e.pin INTO disable_operation,correlation,generation,effect,purpose,fingerprint,observation,admin_origin,realm,audience,selected_pin");
        Patch(Next,"DECLARE d record;","DECLARE d record; selected_pin text;");
        Patch(Next,"AND r.observation=s.step)","AND r.observation=s.step AND (s.n=1 OR r.vault_provider_pin=e.pin))");
        Patch(Next,"ORDER BY e.kind,e.op,s.n LIMIT 1;", """
            ORDER BY CASE WHEN e.kind=nullif(current_setting('crm.retirement_record_kind',true),'')
                       AND e.op=nullif(current_setting('crm.retirement_record_effect',true),'')::uuid THEN 0 ELSE 1 END,
                     CASE WHEN (e.kind,e.op)>(d.retirement_cursor_kind,d.retirement_cursor_effect) THEN 0 ELSE 1 END,e.kind,e.op,s.n LIMIT 1;
            """);
        Patch(Next,"RETURN QUERY SELECT d.operation_id,d.correlation_id,d.generation_id,NULL::uuid","""
            SELECT CASE WHEN count(DISTINCT r.vault_provider_pin)=1 THEN min(r.vault_provider_pin) END INTO selected_pin
              FROM platform.preparation_retirement_receipts r WHERE r.tenant_id=t AND r.disable_operation=d.operation_id AND r.observation='vault_retired_v1';
            PERFORM set_config('crm.selected_vault_pin',coalesce(selected_pin,''),true);
            RETURN QUERY SELECT d.operation_id,d.correlation_id,d.generation_id,NULL::uuid
            """);
        Patch(Next,"NULL::text,NULL::text,NULL::text;","""
            NULL::text,NULL::text,NULL::text;
              ELSE
                PERFORM set_config('crm.selected_vault_pin',coalesce(selected_pin,''),true);
                IF current_setting('crm.retirement_advance',true)='on' THEN
                  PERFORM set_config('synchronous_commit','on',true);
                  UPDATE platform.installation_disable_intents x SET retirement_cursor_kind=purpose,retirement_cursor_effect=effect
                    WHERE x.tenant_id=t AND x.operation_id=d.operation_id;
                END IF;
                RETURN NEXT;
            """);
        Patch(Record,"SELECT * INTO v FROM platform.next_preparation_retirement", """
            PERFORM set_config('crm.retirement_advance','off',true);
            PERFORM set_config('crm.retirement_record_kind',kind,true);
            PERFORM set_config('crm.retirement_record_effect',item::text,true);
            SELECT * INTO v FROM platform.next_preparation_retirement
            """);
        Patch(Record,"PERFORM set_config('synchronous_commit','on',true);","""
            IF step IN ('vault_bound_v1','vault_retired_v1') AND (nullif(current_setting('crm.selected_vault_pin',true),'') IS NULL OR
              nullif(current_setting('crm.retirement_provider_pin',true),'') IS DISTINCT FROM current_setting('crm.selected_vault_pin',true)) THEN RETURN false; END IF;
            PERFORM set_config('synchronous_commit','on',true);
            """);
        Patch(Record,"observation,correlation_id)","observation,correlation_id,vault_provider_pin)");
        Patch(Record,"fp,step,v.correlation);","fp,step,v.correlation,CASE WHEN step<>'client_disabled' THEN nullif(current_setting('crm.retirement_provider_pin',true),'') END);");

        foreach (var group in patches.GroupBy(p=>p.Signature))
        {
            var changes=upgrade ? group.AsEnumerable() : group.Reverse();
            var body=string.Join("\n",changes.Select(p=>$$"""
                IF cardinality(string_to_array(definition,$old${{p.Old}}$old$))<>2 THEN RAISE EXCEPTION 'unexpected provider pin function %','{{p.Signature}}'; END IF;
                definition:=replace(definition,$old${{p.Old}}$old$,$new${{p.New}}$new$);
                """));
            m.Sql($$"""
                DO $patch$ DECLARE definition text; BEGIN
                  definition:=pg_get_functiondef('{{group.Key}}'::regprocedure);
                  {{body}}
                  EXECUTE definition;
                END $patch$;
                """);
        }

        void Patch(string signature,string original,string replacement) =>
            patches.Add(upgrade ? (signature,original,replacement) : (signature,replacement,original));
    }

    protected override void Down(MigrationBuilder m)
    {
        m.Sql("""
            LOCK TABLE platform.installations,platform.installation_credential_intents,platform.installation_issuer_provision_intents,
              platform.preparation_retirement_receipts,platform.installation_disable_intents IN ACCESS EXCLUSIVE MODE;
            DO $f$ DECLARE t record; BEGIN
              IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'provider pin downgrade requires read committed'; END IF;
              FOR t IN SELECT id FROM platform.tenants LOOP
                PERFORM set_config('crm.tenant_id',t.id::text,true);
                IF EXISTS(SELECT FROM platform.installation_credential_intents WHERE vault_provider_pin IS NOT NULL)
                  OR EXISTS(SELECT FROM platform.installation_issuer_provision_intents WHERE vault_provider_pin IS NOT NULL)
                  OR EXISTS(SELECT FROM platform.preparation_retirement_receipts)
                  OR EXISTS(SELECT FROM platform.installation_disable_intents WHERE retirement_cursor_effect IS NOT NULL)
                  THEN RAISE EXCEPTION 'retirement history exists; use a forward fix'; END IF;
              END LOOP;
            END $f$;
            """);
        Functions(m,false);
        m.Sql("""
            DROP TRIGGER pin_preparation_writer ON platform.installation_credential_intents;
            DROP TRIGGER pin_preparation_writer ON platform.installation_issuer_provision_intents;
            DROP FUNCTION platform.pin_preparation_writer();
            ALTER TABLE platform.installation_credential_intents DROP COLUMN vault_provider_pin;
            ALTER TABLE platform.installation_issuer_provision_intents DROP COLUMN vault_provider_pin;
            ALTER TABLE platform.preparation_retirement_receipts DROP COLUMN vault_provider_pin;
            ALTER TABLE platform.installation_disable_intents DROP COLUMN retirement_cursor_kind, DROP COLUMN retirement_cursor_effect;
            """);
    }
}
