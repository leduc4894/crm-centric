using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

// A Keycloak client disable acts on the whole client, not on one audience.
// Keep its installation/generation ownership permanently bound across trust
// revisions so an in-flight or retried disable cannot target a reassignment.
[DbContext(typeof(PlatformDbContext))]
[Migration("20261128630000_IntegrationReceiverClientOwnership")]
public sealed class IntegrationReceiverClientOwnership : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'receiver client ownership migration requires read committed'; END IF; END $b$;
        LOCK TABLE platform.integration_receiver_trust_head,platform.integration_receiver_trust_history IN ACCESS EXCLUSIVE MODE;
        CREATE TABLE platform.integration_receiver_client_owners (
          identity_hash bytea PRIMARY KEY CHECK(octet_length(identity_hash)=32),issuer text NOT NULL,client_id text NOT NULL,
          tenant_id uuid NOT NULL,installation_id uuid NOT NULL,generation_id uuid NOT NULL
        );
        ALTER TABLE platform.integration_receiver_client_owners ENABLE ROW LEVEL SECURITY;
        ALTER TABLE platform.integration_receiver_client_owners FORCE ROW LEVEL SECURITY;
        CREATE POLICY integration_receiver_client_owners_tenant ON platform.integration_receiver_client_owners
          USING(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK(tenant_id=NULLIF(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON platform.integration_receiver_client_owners FROM PUBLIC;
        CREATE FUNCTION platform.bind_integration_receiver_clients(p_snapshot bytea) RETURNS void
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        DECLARE v_doc jsonb; v_item jsonb; v_issuer text; v_client text; v_tenant uuid; v_installation uuid; v_generation uuid;
          v_hash bytea; v_existing platform.integration_receiver_client_owners%ROWTYPE; v_previous text;
        BEGIN
          v_previous:=current_setting('crm.tenant_id',true);
          v_doc:=convert_from(p_snapshot,'UTF8')::jsonb;
          IF jsonb_typeof(v_doc)<>'object' OR jsonb_typeof(v_doc->'bindings') IS DISTINCT FROM 'array' THEN RAISE EXCEPTION 'INTEGRATION_RECEIVER_TRUST_INVALID'; END IF;
          FOR v_item IN SELECT value FROM jsonb_array_elements(v_doc->'bindings') LOOP
            IF jsonb_typeof(v_item)<>'object' OR jsonb_typeof(v_item->'issuer') IS DISTINCT FROM 'string' OR jsonb_typeof(v_item->'clientId') IS DISTINCT FROM 'string' OR
              jsonb_typeof(v_item->'tenantId') IS DISTINCT FROM 'string' OR jsonb_typeof(v_item->'installationId') IS DISTINCT FROM 'string' OR jsonb_typeof(v_item->'generationId') IS DISTINCT FROM 'string' OR
              char_length(v_item->>'issuer') NOT BETWEEN 1 AND 2048 OR char_length(v_item->>'clientId') NOT BETWEEN 1 AND 512 OR
              (v_item->>'tenantId') !~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$' OR
              (v_item->>'installationId') !~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$' OR
              (v_item->>'generationId') !~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$' THEN RAISE EXCEPTION 'INTEGRATION_RECEIVER_TRUST_INVALID'; END IF;
            v_issuer:=v_item->>'issuer'; v_client:=v_item->>'clientId'; v_tenant:=(v_item->>'tenantId')::uuid;
            v_installation:=(v_item->>'installationId')::uuid; v_generation:=(v_item->>'generationId')::uuid;
            IF v_tenant='00000000-0000-0000-0000-000000000000'::uuid OR v_installation='00000000-0000-0000-0000-000000000000'::uuid OR v_generation='00000000-0000-0000-0000-000000000000'::uuid THEN RAISE EXCEPTION 'INTEGRATION_RECEIVER_TRUST_INVALID'; END IF;
            v_hash:=sha256(convert_to(v_issuer,'UTF8')||decode('00','hex')||convert_to(v_client,'UTF8'));
            PERFORM set_config('crm.tenant_id',v_tenant::text,true);
            INSERT INTO platform.integration_receiver_client_owners(identity_hash,issuer,client_id,tenant_id,installation_id,generation_id)
              VALUES(v_hash,v_issuer,v_client,v_tenant,v_installation,v_generation) ON CONFLICT(identity_hash) DO NOTHING;
            SELECT * INTO v_existing FROM platform.integration_receiver_client_owners WHERE identity_hash=v_hash;
            IF NOT FOUND OR v_existing.issuer<>v_issuer OR v_existing.client_id<>v_client OR v_existing.tenant_id<>v_tenant OR
              v_existing.installation_id<>v_installation OR v_existing.generation_id<>v_generation THEN RAISE EXCEPTION 'INTEGRATION_CLIENT_OWNERSHIP_CONFLICT'; END IF;
          END LOOP;
          PERFORM set_config('crm.tenant_id',coalesce(v_previous,''),true);
        END $f$;
        CREATE FUNCTION platform.guard_integration_receiver_client_ownership() RETURNS trigger
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $f$
        BEGIN PERFORM platform.bind_integration_receiver_clients(NEW.snapshot); RETURN NEW; END $f$;
        REVOKE ALL ON FUNCTION platform.bind_integration_receiver_clients(bytea),platform.guard_integration_receiver_client_ownership() FROM PUBLIC;
        DO $b$ DECLARE entry record; BEGIN
          FOR entry IN SELECT snapshot FROM platform.integration_receiver_trust_history ORDER BY revision LOOP
            PERFORM platform.bind_integration_receiver_clients(entry.snapshot);
          END LOOP;
        END $b$;
        CREATE TRIGGER integration_receiver_client_ownership_guard BEFORE INSERT ON platform.integration_receiver_trust_history
          FOR EACH ROW EXECUTE FUNCTION platform.guard_integration_receiver_client_ownership();
        ALTER TABLE platform.integration_receiver_trust_history ENABLE ALWAYS TRIGGER integration_receiver_client_ownership_guard;
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $b$ BEGIN
          IF current_setting('transaction_isolation')<>'read committed' THEN RAISE EXCEPTION 'receiver client ownership downgrade requires read committed'; END IF;
          LOCK TABLE platform.integration_receiver_trust_head,platform.integration_receiver_trust_history,platform.integration_receiver_client_owners IN ACCESS EXCLUSIVE MODE;
          IF EXISTS(SELECT FROM platform.integration_receiver_trust_history) THEN RAISE EXCEPTION 'receiver client ownership exists; use a forward fix'; END IF;
          -- This exclusive, single statement temporarily lets the table owner
          -- inspect all tenants; an exception rolls the DDL back atomically.
          EXECUTE 'ALTER TABLE platform.integration_receiver_client_owners NO FORCE ROW LEVEL SECURITY';
          IF EXISTS(SELECT FROM platform.integration_receiver_client_owners) THEN RAISE EXCEPTION 'receiver client ownership exists; use a forward fix'; END IF;
          EXECUTE 'ALTER TABLE platform.integration_receiver_client_owners FORCE ROW LEVEL SECURITY';
          EXECUTE 'DROP TRIGGER integration_receiver_client_ownership_guard ON platform.integration_receiver_trust_history';
          EXECUTE 'DROP FUNCTION platform.guard_integration_receiver_client_ownership()';
          EXECUTE 'DROP FUNCTION platform.bind_integration_receiver_clients(bytea)';
          EXECUTE 'DROP TABLE platform.integration_receiver_client_owners';
        END $b$;
        """);
}
