# Wave 3 Plan 4 manual event review UI

The user authorized Wave 3 Plan 4 on wave-3 using SDD and approved showing the admitted source and type to authorized administrators. The [plan](../superpowers/plans/2026-12-03-wave-3-plan-4-event-contact-timeline.md) and [attachment implementation](2026-12-03-plan-4-event-attachment-handoff.md) define the review flow. Work started at 6ef3efe7. The local commit is titled “Add manual event review to connection administration”.

ConnectionsPage mounts EventReview in the existing authenticated, HTTPS-only tenant session. It pages through the pending queue, shows the original catalog labels, and lets the operator select a candidate explicitly or enter an existing contact UUID. A fresh SDK GET verifies the record and reads its strong ETag before the operator can confirm. A failed confirmation clears the verified snapshot, retains the typed UUID and requires another read and confirmation. The queue, verified contact and pending work reset on session changes. Rendering uses individual metadata fields and omits event payloads and extracted emails. The receipt links to the contact. No contract, generated SDK, migration or dependency changed.

Changed files include the two connections components, EventReview.test.tsx, the existing crmClient adapter, this handoff and the roadmap. Focused local verification used the repository node_modules with LD_LIBRARY_PATH set to .local/plan3-runtime.

- RED — npm test --workspace @crm-centric/crm-web -- src/connections/EventReview.test.tsx failed 6/6 because the review UI was absent.
- GREEN — the same command passed 6/6. After adding the cursor and candidate case, npm test --workspace @crm-centric/crm-web -- src/connections src/contacts/crmClient.test.ts passed 66/66 across three files, zero skipped.
- npm run typecheck --workspace @crm-centric/crm-web and npm run lint --workspace @crm-centric/crm-web both passed.
- No full suite, CI, remote E2E, restore, security, OpenBao release or compatibility gate run in this UI slice. The existing PostgreSQL and timeline evidence is in the attachment handoff. The coordinator owns remaining focused exit verification and the projection worker host. Gate review on the final candidate is outstanding.

Next step is independent UI review, worker host implementation and integrated Plan 4 verification. No unrelated working tree changes were included.

## Task 5 independent review correction

The review requested same-session navigation for all three contact links and distinguishable queue actions. On wave-3 at cb7ea958, changed EventReview.tsx to use the typed TanStack Router contact route for the candidate, inspected contact and successful attachment. Each review button includes the event type and inbox ID in its accessible name. Updated EventReview.test.tsx and added EventReviewNavigation.test.tsx. The latter exercises the application router, AuthProvider, TenantProvider and actual contact detail UI with a synthetic authenticated session and mocked API. Each ordinary link click renders the contact heading and sends a tenant-scoped authenticated detail GET.

- RED — npm test --workspace @crm-centric/crm-web -- src/connections/EventReview.test.tsx src/connections/EventReviewNavigation.test.tsx failed 4/10. The second row lacked its distinct accessible name and all three link clicks failed to open the contact detail.
- GREEN — npm test --workspace @crm-centric/crm-web -- src/connections src/contacts/crmClient.test.ts passed 69/69 across four files, zero skipped.
- npm run typecheck --workspace @crm-centric/crm-web and npm run lint --workspace @crm-centric/crm-web both passed. Verification used the repository node_modules and .local/plan3-runtime library path.
- The scoped correction commit is titled “Keep event review contact navigation in the authenticated session”. No other working tree changes were present. The coordinator handles remaining integrated verification, gate reporting and independent re-review.
