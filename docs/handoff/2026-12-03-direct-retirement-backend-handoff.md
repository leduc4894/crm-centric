# Direct connection retirement backend handoff — 2026-12-03

Objective: implement Task 2 on `wave-3` according to the [retirement design](../superpowers/specs/2026-12-03-direct-connection-retirement-design.md). The user approved permanent retirement: pending/leased work blocks it, while `no_subscription` events remain reviewable and do not block. Terminal credential operations continue repeated cleanup; active bindings are revoked locally in the retirement transaction. This does not assert that external secrets or copied tokens have been revoked. No production deployment or external deletion was performed.

Backend implementation is committed as `4f10a8e7`; contract/SDK was committed as `49307b22`. It adds migration 820, tenant/admin-scoped retirement and status routes, audit and version preconditions, permanent lifecycle fences, locally revoked bindings and safe error mapping. The database review found no remaining Important issue in scope. Task 2 does not by itself complete Plan 3 or P0 acceptance.

Verification, with .NET SDK 10.0.403 pinned container and analyzers disabled:

- Locked restore and Integration/migrator builds on an isolated candidate matching staged tree `1788b1f2bebe2414a399e19bb5da948850e68e56`: PASS; Integration build had four existing warnings.
- Real PostgreSQL/OpenBao candidate filter, including 87-migration history, retirement, admission/claim/publication races in both orders, enabled worker/restore-fence HTTP, migration/role and rollback checks: PASS 36/36.
- Broad working-tree regression before fixture corrections: FAIL, 108 passed and 7 failed out of 115. All seven failures were older rollback fixtures that crossed the existing migration 720 subscription-revision fence. Seven corrected fixtures and an additional direct-connection 490 rollback test were rerun: PASS 8/8. The broad run itself remains a failure and has not been rerun in full.
- Earlier expanded PostgreSQL/dispatch/OpenBao filter: PASS 25/25; focused updated mutation, reservation race and OpenBao filter: PASS 4/4. Detailed commands and evidence are in `.superpowers/sdd/2026-12-03-direct-connection-retirement/task-2-report.md`.

Pre-existing unrelated outbound work remains uncommitted, including migrations 470/480 and changes in `DatabaseRoleGrants.cs` and `MigrationTests.cs`. The commit staged only retirement-related hunks: clean history count 87; the shared workspace with 470/480 remains at 89. Do not discard or blanket-stage that work.

Next: complete remaining approved Plan 3/UI work, consumer coordination, actual-base contract disposition, independent release/security review and the outstanding remote DemoModule E2E and outage/recovery/restore acceptance gates. No claim is made that those gates or the full test suite passed.
