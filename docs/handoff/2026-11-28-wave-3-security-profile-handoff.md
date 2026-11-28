# Wave 3 installation security profile handoff

Objective: clarify replay retention and installation management token/tenant contract before reconsidering any exact security exception. Specs: [ADR-023](../architecture/13-ADR-023-INSTALLATION-CONTRACT.md), [module callbacks](../contracts/MODULE-CALLBACKS.md).

Status: contract wording and independent model/metadata tests updated. Access tokens require issuer-reserved `typ=Bearer`, issuer/audience validation, tenant membership and installation scope; mutations retain role and precondition rules. Replay IDs remain reserved through token expiry plus margin; after safe pruning a fresh token can reuse an ID although clients must generate fresh IDs. Tests are illustrative consumer models, not runtime, database, issuer or migration proof. No OpenAPI wire shape or SDK was changed.

Verification: `.venv/bin/python -m unittest discover -s tests/Contract -p test_wave3_security_contract.py -v` passed 10 tests; `... -p test_wave3_installation.py -q` passed 28 tests; `git diff --check` passed. RED observed for absent profile and replay wording and for null subject accepted by model; tests passed after fixes.

Next: independently re-review the exact contract including egress consent before any security exception. Actual-base compatibility security gate remains failed; 19 intended breaking differences and deployed migration/runtime verification remain open. No approval or gate success is claimed. Controller handoffs and unrelated plan drafts remain uncommitted and untouched.

Review follow-up: the independent membership model now binds issuer as well as subject and tenant; OpenAPI fixture checks HTTP bearer scheme and rejects basic/apiKey mutations. RED targeted management tests: one failure and one error before implementation; GREEN full security contract suite: 10/10. This is still model/contract evidence, not runtime authorization. No policy exception added.

Exact security review checkpoint: the existing opt-in MVP policy now recognizes the assistant-reviewed Wave 3 security contract for actual merge base `dd5dca5720ee6ddea0dc005ccad2be6b93b151a6`, through 2027-02-11 UTC. It binds both operation projections, both OpenAPI semantic documents and an aggregate SHA-256 manifest of all files under `docs/contracts`, ADR-019/023, and the independent security consumer and tests. This candidate-owned record is `independentVerification: false`, not an independent human attestation or runtime/migration proof. Any changed evidence, added contract file, base, operation, or expiry fails closed.

RED: `test_wave3_security_review.py` failed the exact review case before implementation; GREEN 3/3 after. Wave 1 security review regression 6/6 passed. On actual base without opt-in the gate exited 1 `SECURITY_REVIEW_REQUIRED`; with opt-in it exited 1 `CONTRACT_BREAKING` after oasdiff. SDK evaluation was not reached because oasdiff rejected the existing breaking diff; no gate or acceptance pass is claimed. No push.

Additional regression: `test_compatibility.py` without pinned Node/runtime environment failed 13/53 (isolated npm install exit 127 and SDK toolchain checks). Rerun with pinned environment was interrupted during container SDK builds after about one minute to keep this checkpoint scoped; it did not finish and is not a pass. No runner containers remained afterward. Security contract suite passed 10/10.
