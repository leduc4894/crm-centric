BEGIN;
CREATE FUNCTION membership_cutover.digest(t uuid) RETURNS bytea
LANGUAGE sql STABLE STRICT SECURITY DEFINER
SET search_path = pg_catalog SET row_security = off SET timezone = 'UTC'
SET datestyle = 'ISO, YMD' SET bytea_output = 'hex' AS $$
    SELECT sha256(convert_to(jsonb_build_array(
        'crm-membership-baseline-v1', t,
        (SELECT string_agg(encode(sha256(convert_to(to_jsonb(m)::text,'UTF8')),'hex'), '' ORDER BY m.id)
         FROM platform.memberships m WHERE m.tenant_id=t),
        (SELECT string_agg(encode(sha256(convert_to(to_jsonb(i)::text,'UTF8')),'hex'), '' ORDER BY i.id)
         FROM platform.invites i WHERE i.tenant_id=t)
    )::text,'UTF8'))
    WHERE EXISTS (SELECT FROM platform.tenants WHERE id=t)
      AND 2 = (SELECT count(*) FROM pg_trigger
        WHERE tgrelid IN ('platform.memberships'::regclass,'platform.invites'::regclass)
          AND tgname='membership_cutover_' || replace(t::text,'-','')
          AND tgenabled='A' AND tgtype=29 AND NOT tgisinternal AND tgqual IS NULL
          AND tgattr=''::int2vector AND tgconstraint=0 AND NOT tgdeferrable
          AND tgfoid='membership_cutover.reject_frozen_write()'::regprocedure
          AND tgnargs=1 AND tgargs=convert_to(t::text,'UTF8') || decode('00','hex'));
$$;
REVOKE ALL ON FUNCTION membership_cutover.digest(uuid) FROM PUBLIC;
COMMIT;
