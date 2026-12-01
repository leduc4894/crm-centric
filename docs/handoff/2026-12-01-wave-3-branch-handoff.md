# Wave 3 branch handoff — 2026-12-01

Objective: create `wave-3` from the current `main` at the user's request. Created and switched to `wave-3` at `fc335f9`, the same commit as local `main`; `main` was 16 commits ahead of locally known `origin/main`. The pre-existing `wave-3-reserve` and stash are preserved. Creating the branch does not itself authorize implementation.

Context: [Wave 2.5 handoff](2026-12-01-wave-2-5-branch-handoff.md), [roadmap](../roadmap/01-BACKLOG.md), and [redesign handoff](2026-12-01-crm-redesign-handoff.md). Security remains FAIL/deferred; actual-base contract gate is `SECURITY_REVIEW_REQUIRED`; Wave 2 and P0 remain OPEN. Earlier proposed Wave 3 design and acceptance must be reconciled before implementation.

Changed files: this handoff only, uncommitted. Verification: `git status --short --branch`, `git branch --list wave-3`, `git log -1 --oneline`, and `git worktree list` before creation; branch creation succeeded. No code changes, tests, CI, push, or deployment in this session. Next: determine and review the Wave 3 design and prerequisites when requested.

## Phân chia Wave 3 — 2026-12-01

Objective: recommend a Wave 3 plan breakdown with focused local tests per subplan and full suite/GitHub CI at wave exit. Reviewed the current roadmap and event architecture against the branch state; proposed seven plans: (1) design and contract/acceptance reconciliation, (2) connection credentials and catalog, (3) authenticated durable inbound, (4) external identity mapping and timeline, (5) durable outbound delivery, (6) independent simulated systems and operator flows, (7) wave exit. This is a proposal, not an approved design or an implementation plan. Existing DemoModule acceptance and security requirements remain applicable until properly reconciled; `wave-3-reserve` and stash remain untouched.

User specified focused local tests for each subplan and full suite/GitHub CI at wave exit; this does not waive targeted security, PostgreSQL integration, or contract tests relevant to each slice. Changed files in this session: this previously untracked handoff only. Branch `wave-3`, HEAD `fc335f9`; no product code or contract changes. Verification: `git status --short --branch`, `git log -1 --oneline`, and targeted reading of roadmap, event architecture and prior handoff; no tests, full suite, CI, push or deployment run. Next: settle the breakdown, develop the Wave 3 design and reconcile PRD/contracts/ADRs/acceptance before implementation; define precise plan boundaries and focused test commands against the approved design. Security remains FAIL/deferred; Wave 2 and P0 remain OPEN.

## Wave 3 Plan 1 — 2026-12-01

User requested a detailed TDD plan for Plan 1. Added [Plan 1](../superpowers/plans/2026-12-01-wave-3-plan-1-design-contracts.md): baseline reconciliation, design, conditional contract consumer RED/GREEN, test ownership and evidence/handoff. It explicitly preserves existing webhook/DemoModule/P0 requirements until a valid decision changes them; full suite/GitHub CI are reserved for Plan 7. Plan 1 is a proposed plan, not implementation or approval of a new contract. No runtime/product code or contract changed. Branch `wave-3`, HEAD `fc335f9`; new plan and this previously untracked handoff are uncommitted. Verification: reviewed roadmap, event architecture, webhook protocol, contract tooling/test patterns and acceptance matrix; whitespace and relative-link checks on the new documents. No test suite, CI, push or deployment run. Next: review the plan, then execute its baseline/design work; request a concrete decision only if a breaking contract or changed acceptance needs approval. Security remains FAIL/deferred and P0 OPEN.

## Commit tài liệu — 2026-12-01

User authorized committing the Wave 3 Plan 1 and this handoff. The commit contains only these two documentation files; its parent is `fc335f9` on branch `wave-3`. Verification before commit: staged whitespace check and review of staged file list; no product tests or CI run for this documentation-only commit. Next: review and execute Plan 1 when directed. Security remains FAIL/deferred and P0 OPEN.
