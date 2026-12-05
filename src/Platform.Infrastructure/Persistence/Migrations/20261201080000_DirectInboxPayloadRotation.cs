using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Platform.Infrastructure.Persistence.Migrations;

[DbContext(typeof(PlatformDbContext))]
[Migration("20261201080000_DirectInboxPayloadRotation")]
public sealed class DirectInboxPayloadRotation : Migration
{
    protected override void Up(MigrationBuilder migrations) => migrations.Sql("""
        CREATE TABLE integration.direct_inbox_rotation_audit (
          id uuid PRIMARY KEY, tenant_id uuid NOT NULL, inbox_id uuid NOT NULL,
          previous_key_version integer NOT NULL, new_key_version integer NOT NULL,
          correlation_id uuid NOT NULL, created_at timestamptz NOT NULL DEFAULT now(),
          UNIQUE(tenant_id,correlation_id),
          FOREIGN KEY (tenant_id,inbox_id) REFERENCES integration.direct_event_inbox(tenant_id,id)
        );
        ALTER TABLE integration.direct_inbox_rotation_audit ENABLE ROW LEVEL SECURITY;
        ALTER TABLE integration.direct_inbox_rotation_audit FORCE ROW LEVEL SECURITY;
        CREATE POLICY direct_inbox_rotation_audit_tenant ON integration.direct_inbox_rotation_audit
          USING (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid)
          WITH CHECK (tenant_id=nullif(current_setting('crm.tenant_id',true),'')::uuid);
        REVOKE ALL ON integration.direct_inbox_rotation_audit FROM PUBLIC;
        CREATE FUNCTION integration.rotate_direct_inbox_payload(t uuid,box uuid,connection uuid,expected text,replacement text,correlation uuid)
        RETURNS boolean LANGUAGE plpgsql SET search_path=pg_catalog AS $f$
        DECLARE old_version integer; new_version integer; changed integer;
        BEGIN
          IF current_setting('transaction_isolation') <> 'read committed' THEN RAISE EXCEPTION 'DIRECT_ROTATION_ISOLATION_INVALID'; END IF;
          IF t IS NULL OR box IS NULL OR connection IS NULL OR correlation IS NULL OR expected IS NULL OR replacement IS NULL
              OR expected !~ '^vault:v[1-9][0-9]{0,8}:[A-Za-z0-9+/=]+$'
              OR replacement !~ '^vault:v[1-9][0-9]{0,8}:[A-Za-z0-9+/=]+$'
              OR length(replacement)>524288 THEN RAISE EXCEPTION 'DIRECT_ROTATION_ARGUMENT_INVALID'; END IF;
          old_version := substring(split_part(expected,':',2) from 2)::integer;
          new_version := substring(split_part(replacement,':',2) from 2)::integer;
          IF new_version<old_version THEN RAISE EXCEPTION 'DIRECT_ROTATION_VERSION_INVALID'; END IF;
          PERFORM FROM integration.direct_connections c WHERE (c.tenant_id,c.id)=(t,connection) AND c.state='active' FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          PERFORM FROM integration.direct_event_inbox i WHERE (i.tenant_id,i.id,i.connection_id)=(t,box,connection)
            AND NOT i.legal_hold AND i.ciphertext=expected FOR UPDATE;
          IF NOT FOUND THEN RETURN false; END IF;
          INSERT INTO integration.direct_inbox_rotation_audit(id,tenant_id,inbox_id,previous_key_version,new_key_version,correlation_id)
            VALUES(gen_random_uuid(),t,box,old_version,new_version,correlation)
            ON CONFLICT (tenant_id,correlation_id) DO NOTHING;
          GET DIAGNOSTICS changed=ROW_COUNT;
          IF changed=0 THEN RETURN false; END IF;
          IF new_version>old_version THEN
            UPDATE integration.direct_event_inbox i SET ciphertext=replacement
              WHERE (i.tenant_id,i.id,i.connection_id)=(t,box,connection)
                AND NOT i.legal_hold AND i.ciphertext=expected;
            GET DIAGNOSTICS changed=ROW_COUNT;
            IF changed<>1 THEN RAISE EXCEPTION 'DIRECT_ROTATION_STALE'; END IF;
          END IF;
          RETURN true;
        END $f$;
        REVOKE ALL ON FUNCTION integration.rotate_direct_inbox_payload(uuid,uuid,uuid,text,text,uuid) FROM PUBLIC;
        """);
    protected override void Down(MigrationBuilder migrations) => migrations.Sql("""
        LOCK TABLE integration.direct_inbox_rotation_audit IN ACCESS EXCLUSIVE MODE;
        ALTER TABLE integration.direct_inbox_rotation_audit NO FORCE ROW LEVEL SECURITY;
        DO $f$ BEGIN IF EXISTS(SELECT FROM integration.direct_inbox_rotation_audit) THEN RAISE EXCEPTION 'DIRECT_ROTATION_ROLLBACK_UNSAFE'; END IF; END $f$;
        DROP FUNCTION integration.rotate_direct_inbox_payload(uuid,uuid,uuid,text,text,uuid);
        DROP TABLE integration.direct_inbox_rotation_audit;
        """);
}
