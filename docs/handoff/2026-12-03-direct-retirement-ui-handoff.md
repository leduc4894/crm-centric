# Direct connection retirement UI handoff — 2026-12-03

Objective: implement Task 3 of [retirement design](../superpowers/specs/2026-12-03-direct-connection-retirement-design.md) on `wave-3`. User approved permanent retirement with pending/leased work blocking and unsubscribed events retained. Contract `49307b2`, backend `4f10a8e7`.

Status: independent review passed; UI changes included in the commit containing this handoff. Changed `apps/crm-web/src/connections/ConnectionsPage.tsx` and `ConnectionsPage.test.tsx`; `.superpowers/sdd/2026-12-03-direct-connection-retirement/task-3-report.md` and `task-3.diff` contain detailed evidence and review patch. No SDK edits or deploy. Existing unrelated outbound work is also uncommitted; do not stage indiscriminately.

Verification: focused frontend tests PASS 33/33; full frontend tests PASS 337/337 before adding final timeout test; typecheck and build PASS, build warns >500 kB chunk. First status-loading test demonstrated RED before code; later coverage did not, so strict TDD evidence is incomplete. UI lacks client-side role information and relies on backend owner/admin authorization, displaying an explanatory 403. Review this against task acceptance. Timeout test simulates a timeout exception rather than the timer.

Next: continue the remaining Plan 3 release and acceptance gates. Remaining Plan 3/P0 release gates including remote DemoModule and restore are not claimed complete.

Review follow-up: 412 followed by a failed connection or credential read could leave stale status enabled. Two regression cases were observed RED, then passed after clearing status and setting uncertainty before reconciliation; focused tests PASS 35/35, fresh typecheck and build PASS. Full frontend suite has not been rerun since this fix. Independent review passed; this follow-up is included in the same commit.
