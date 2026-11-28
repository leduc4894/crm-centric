# Wave 3 installation security profile handoff

Objective: clarify replay retention and installation management token/tenant contract before reconsidering any exact security exception. Specs: [ADR-023](../architecture/13-ADR-023-INSTALLATION-CONTRACT.md), [module callbacks](../contracts/MODULE-CALLBACKS.md).

Status: contract wording and independent model/metadata tests updated. Access tokens require issuer-reserved `typ=Bearer`, issuer/audience validation, tenant membership and installation scope; mutations retain role and precondition rules. Replay IDs remain reserved through token expiry plus margin; after safe pruning a fresh token can reuse an ID although clients must generate fresh IDs. Tests are illustrative consumer models, not runtime, database, issuer or migration proof. No OpenAPI wire shape or SDK was changed.

Verification: `.venv/bin/python -m unittest discover -s tests/Contract -p test_wave3_security_contract.py -v` passed 10 tests; `... -p test_wave3_installation.py -q` passed 28 tests; `git diff --check` passed. RED observed for absent profile and replay wording and for null subject accepted by model; tests passed after fixes.

Next: independently re-review the exact contract including egress consent before any security exception. Actual-base compatibility security gate remains failed; 19 intended breaking differences and deployed migration/runtime verification remain open. No approval or gate success is claimed. Controller handoffs and unrelated plan drafts remain uncommitted and untouched.
