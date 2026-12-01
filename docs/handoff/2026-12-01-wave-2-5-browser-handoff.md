# Default organization browser and operations checkpoint

On branch `wave-2.5`, Task 4 of the [implementation plan](../superpowers/plans/2026-12-01-wave-2-5-default-organization.md) verifies the [default-organization design](../superpowers/specs/2026-12-01-wave-2-5-default-organization-design.md). The user authorized implementation with security review deferred. Runtime input revision was `b20ff22ef47674a0127fddfd592edf0ac45244aa`. Task 4 adds test, Compose environment wiring and runbook changes on that revision. It preserves the pre-existing untracked branch handoff.

The browser fixture uses disposable project-labeled Docker volumes, a real Keycloak realm, synthetic staff, memberships and contacts, and Chromium. The fixture seeds synthetic memberships directly. This exercise does not certify a deployment's operator provisioning policy. See the [operator runbook](../operations/12-DEFAULT-ORGANIZATION.md) for production provisioning, inventory, coordinated cutover and rollback. Local database data from another project was outside the test scope.

Changed `compose.yaml`, contact/browser fixture tests under `apps/crm-web/tests/e2e/`, the runbook, its read-only inventory SQL, the acceptance matrix and this handoff. The runbook covers the window before a ready browser revalidates, including background timer throttling. Membership authorization remains enforced on each scoped API request. The new setting controls initial and refreshed UI context.

## Focused verification

- The original isolated real-provider scenario failed waiting for the removed Tenant A button (10-second assertion timeout).
- `python3 -m unittest discover -s tests/Contract -p test_default_organization.py -v` passed 1/1.
- `dotnet test tests/Integration/Integration.csproj --no-restore --filter 'FullyQualifiedName~DefaultOrganizationTests|FullyQualifiedName~TenantIsolationTests|FullyQualifiedName~TenantAuthorizationTests|FullyQualifiedName~OidcAuthenticationTests'` passed 48/48, zero skipped, using SDK 10.0.403 and PostgreSQL Testcontainers.
- `npm run test -w apps/crm-web -- --run src/tenant src/contacts/contactSession.test.tsx config/tenantProxy.test.ts tests/e2e/realOidcFixture.test.ts` passed 35/35 across six files.
- `python3 scripts/contracts/check.py` initially returned SDK_TOOLCHAIN_UNAVAILABLE with the shell's default Node. With pinned Node 24.22.2 and npm 11.19.1 it passed SDK_GENERATED_CURRENT.
- `python3 scripts/contracts/compatibility.py --base-ref origin/main --mvp-reviewed-policy` failed SECURITY_REVIEW_REQUIRED against `dd5dca5720ee6ddea0dc005ccad2be6b93b151a6`, correlation `aed6d594-417b-42ae-91d3-08a67729bcc4`. The gate requires review of the new operation's authorization contract before it can report compatibility.

Full local suite and hosted CI were not run. No push, deployment, live-data migration, backup restore or remote acceptance drill was performed. Security remains FAIL/deferred. Wave 2 and P0 remain OPEN. Obtain the authorization-contract review, then schedule authorized CI and the remote DemoModule, concurrent duplicate, tenant isolation, outage/recovery and restore acceptance drills.

## Real-provider exit evidence

Commit `1709a763086e1d95d8e5baecfbd7bf752489f398` captures the tested code, fixture, Compose and runbook files. The evidence-only follow-up updates this handoff and the acceptance matrix.

- `CRM_REAL_OIDC_TEST=1 npm exec --workspace apps/crm-web -- playwright test tests/e2e/contacts.spec.ts tests/e2e/browser-oidc.spec.ts --project=chromium --grep 'real provider signs|contact persists'` passed 2/2 with zero skips in 4.1 minutes on local Linux, Docker 29.9.3 and Chromium. The fixture started Keycloak and disposable PostgreSQL. The owner and agent opened the synthetic contact without a picker. The owner created a field, and the agent's attempt returned 403. A separate user with only the other tenant was denied. Revoking the agent in the fixture database and revalidating on focus removed the draft. Logout and sign-in as the revoked agent kept the previous record hidden even when an earlier write response settled.
- The same contacts test ran the runbook's read-only inventory, confirmed two active memberships, one verified active owner and one synthetic contact in the selected tenant, recreated the API with an invalid setting, observed the configuration error, restored the prior setting and reopened the same contact. Both inventory result sets matched exactly. The two real-provider runs left zero matching fixture containers and volumes. Production backup/restore and authorized owner provisioning were not rehearsed in this browser fixture.
- `npm run typecheck -w apps/crm-web`, `npm run lint -w apps/crm-web`, `bash tests/ClientConsumers/run.sh` (PACKAGED_CONSUMERS_OK), and `git diff --check` passed.

## Final review fixes

Under the approved [Wave 2.5 plan](../superpowers/plans/2026-12-01-wave-2-5-default-organization.md), commit `f2aaea5` on `wave-2.5` implements the [design](../superpowers/specs/2026-12-01-wave-2-5-default-organization-design.md) landing in the callback route. Successful authentication replaces the callback history entry with contacts. Failure and anonymous states retain the clean callback path. Contact detail routing stays scoped to its own route.

Changed the web router and route tests, the Playwright contact scenario and OIDC fixture, and the web README. The operator guide now covers the exact unscoped lookup, API deployment setting, runbook and header rules for ingress.

- RED: `npm run test -w apps/crm-web -- --run src/router.test.tsx` failed only the new successful-callback test (1 failed, 8 passed).
- GREEN: `npm run test -w apps/crm-web -- --run src/router.test.tsx src/callbackRouter.test.tsx tests/e2e/realOidcFixture.test.ts` passed 13/13. Web typecheck, web lint and `git diff --check` passed.
- `CRM_REAL_OIDC_TEST=1 npm exec --workspace apps/crm-web -- playwright test tests/e2e/contacts.spec.ts --project=chromium --grep 'contact persists'` passed 1/1 in 2.1 minutes. The first launch lacked libatk. The retry used this checkout's local Chromium runtime libraries. A signed-in owner saw the contact list before any navigation click.

The pre-existing untracked branch-creation handoff remains separate. Full local suite, hosted CI and remote acceptance drills were outside this review-fix pass. The authorization-contract review and P0 acceptance gates above remain open.

The separate `CRM_REAL_OIDC_TEST=1 npm exec --workspace apps/crm-web -- playwright test tests/e2e/browser-oidc.spec.ts --project=chromium --grep 'real provider signs'` passed 1/1 in 1.4 minutes on the fix commit, including failed callback, replay, denial, logout and bearer checks.
