-- Install once as the trusted owner. Freeze each selected tenant in a short,
-- dedicated transaction before taking its membership and invitation baseline.
BEGIN;
CREATE SCHEMA membership_cutover;
REVOKE ALL ON SCHEMA membership_cutover FROM PUBLIC;

CREATE FUNCTION membership_cutover.reject_frozen_write() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog AS $$
DECLARE frozen_tenant CONSTANT uuid := TG_ARGV[0]::uuid;
BEGIN
    IF TG_OP <> 'INSERT' AND OLD.tenant_id = frozen_tenant THEN
        RAISE EXCEPTION 'MEMBERSHIP_CUTOVER_FROZEN' USING ERRCODE = '55000';
    END IF;
    IF TG_OP <> 'DELETE' AND NEW.tenant_id = frozen_tenant THEN
        RAISE EXCEPTION 'MEMBERSHIP_CUTOVER_FROZEN' USING ERRCODE = '55000';
    END IF;
    RETURN NULL; -- AFTER ROW trigger
END
$$;

CREATE FUNCTION membership_cutover.freeze(selected_tenant uuid) RETURNS void
LANGUAGE plpgsql STRICT SET search_path = pg_catalog AS $$
DECLARE
    relation regclass;
    trigger_name text := 'membership_cutover_' || replace(selected_tenant::text, '-', '');
BEGIN
    -- Drain in-flight table writers before publishing either fence.
    LOCK TABLE platform.memberships, platform.invites IN SHARE ROW EXCLUSIVE MODE;
    IF NOT EXISTS (SELECT FROM platform.tenants WHERE id = selected_tenant) THEN
        RAISE EXCEPTION 'MEMBERSHIP_CUTOVER_TENANT_UNKNOWN' USING ERRCODE = '22023';
    END IF;
    FOREACH relation IN ARRAY ARRAY['platform.memberships'::regclass, 'platform.invites'::regclass]
    LOOP
        EXECUTE format('CREATE TRIGGER %I AFTER INSERT OR DELETE OR UPDATE ON %s
            FOR EACH ROW EXECUTE FUNCTION membership_cutover.reject_frozen_write(%L)',
            trigger_name, relation, selected_tenant);
        EXECUTE format('ALTER TABLE %s ENABLE ALWAYS TRIGGER %I', relation, trigger_name);
    END LOOP;
END
$$;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA membership_cutover FROM PUBLIC;
COMMIT;
