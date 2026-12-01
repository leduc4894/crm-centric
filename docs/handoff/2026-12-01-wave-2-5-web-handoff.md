# Wave 2.5 web organization lookup

Task 3 of the [plan](../superpowers/plans/2026-12-01-wave-2-5-default-organization.md) and [design](../superpowers/specs/2026-12-01-wave-2-5-default-organization-design.md) is implemented on wave-2.5 in 3256a68. The user approved implementation and deferred the security review.

The web client requests the authenticated default organization on each authenticated session. It validates the response against the generated SDK shape and accepts only an active organization. Each lookup checks the live auth snapshot and access token while the request is in flight. Logout, reauthentication and retries close the previous selection. An observed membership denial on a scoped CRM request also closes the selection, disposing the route's cache and drafts. Operation-specific role denial retains the existing mutation behavior.

Changed the tenant client, provider, account panel and their tests, the development loopback proxy and its tests, AuthClient invalidation, CRM client and ContactShell, contact session tests, CustomFieldsPage and its tests. The legacy backend tenant-list route remains available. The pre-existing untracked branch handoff remains untouched.

## Verification

Commands use the repository-local libatomic runtime in .local/plan3-runtime.

- Initial focused Vitest RED for TenantProvider, TenantPicker and tenantProxy had 6 failures and 7 passes. The existing client failed the automatic selection and error UX expectations, and the proxy did not forward the new route.
- Targeted contact-session and tenant client RED had 2 failures for observed revocation and upstream correlation header preservation. The reused-identity/token stale 401 case independently failed on the intermediate implementation.
- Final `npm run test -w apps/crm-web -- --run src/tenant src/contacts/contactSession.test.tsx src/settings/CustomFieldsPage.test.tsx src/contacts/ContactShell.test.tsx src/contacts/crmClient.test.ts src/auth/authClient.test.ts config/tenantProxy.test.ts` passed 116/116 across 9 files.
- `npm run typecheck -w apps/crm-web`, `npm run lint -w apps/crm-web` and `git diff --check` passed.
- Full local suite, real-IdP browser tests, hosted CI, deployment and P0 drills were not run in Task 3.

Next, run Task 4 against an isolated database and real IdP. Update browser fixtures and workflows that click tenant buttons, exercise authorized and denied accounts plus live revocation, and verify rollout/rollback. The web client reacts to server-reported revocation when it makes a scoped request. The browser does not receive a server push on operator configuration changes. Security review, Wave 2 and P0 acceptance remain open.

## Task 3 review round 1

Commit ebb87bd on wave-2.5 addresses three review findings. A ready tab now revalidates on window focus and every 60 seconds while its event loop runs. An unchanged organization preserves the draft. A changed organization remounts the tenant-scoped route and clears its previous cache and form state. A failed refresh closes the selection. The browser observes an operator change at the next completed lookup. Background browser throttling or suspension can delay timers. Coordinate a maintenance window or invalidate sessions when operational cutover requires an immediate stop to writes.

ContactShell and CustomFieldsPage now capture the exact authenticated snapshot and reject completions after a same-identity, same-token rollover, including the interval before React processes the new snapshot. The scoped CRM client validates backend correlation IDs before reporting a current 401 to AuthClient.

- RED: focused contactSession.test.tsx produced 3 failures and 7 passes for live A→B cutover, same-credential session rollover, and scoped 401 correlation.
- GREEN: `npm run test -w apps/crm-web -- --run src/tenant src/contacts/contactSession.test.tsx src/settings/CustomFieldsPage.test.tsx src/contacts/ContactShell.test.tsx src/contacts/ContactList.test.tsx src/contacts/ContactForm.test.tsx src/contacts/crmClient.test.ts src/auth/authClient.test.ts config/tenantProxy.test.ts` passed 147/147 in 11 files. A timer-driven test covers cutover in a continuously open tab and closes it on a subsequent 503. An actual route and form test covers focus-driven cutover and disposal of the previous draft.
- `npm run typecheck -w apps/crm-web`, `npm run lint -w apps/crm-web`, and `git diff --check` passed. Full local suite, hosted CI and browser verification remain outside this task.

The pre-existing untracked branch handoff was preserved. Next steps are review and Task 4 browser, operations and exit evidence.
