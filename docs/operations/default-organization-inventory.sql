BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SELECT t.id, t.status,
       (SELECT count(*) FROM platform.memberships m WHERE m.tenant_id = t.id) AS memberships,
       (SELECT count(*) FROM platform.memberships m WHERE m.tenant_id = t.id AND m.status = 'active') AS active_memberships,
       (SELECT count(*) FROM platform.memberships m WHERE m.tenant_id = t.id AND m.role = 'owner' AND m.status = 'active'
          AND EXISTS (SELECT 1 FROM platform.staff_bindings b WHERE b.issuer = m.issuer AND b.subject = m.subject AND b.status = 'active')) AS verified_active_owners,
       (SELECT count(*) FROM crm.contacts c WHERE c.tenant_id = t.id) AS contacts_including_deleted
FROM platform.tenants t
ORDER BY t.id;
COMMIT;
