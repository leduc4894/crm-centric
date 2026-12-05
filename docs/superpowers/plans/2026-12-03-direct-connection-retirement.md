# Direct connection retirement Implementation Plan

> **For agentic workers:** Follow superpowers:subagent-driven-development sequentially, one coding agent at a time; preserve prior dirty outbound work and use the current branch.

**Goal:** Let tenant admins permanently stop a direct connection while preserving accepted work and tombstones for at least 90 days.

**Architecture:** Add immutable retirement marker and separately versioned API receipt; retain legacy disabled response. Fence retirement against admission, credential, catalog and work operations; reject unresolved work and keep tombstones indefinitely.

**Tech Stack:** .NET 10, PostgreSQL/Testcontainers, OpenAPI/JSON Schema, pinned SDK generation.

**Spec:** [Direct connection retirement design](../specs/2026-12-03-direct-connection-retirement-design.md).

## Global constraints

- Tenant comes only from authentication; scope `integrations.install`, tenant-admin authorization and strong If-Match. Existing closed connection schemas and v1 installation contract must remain compatible.
- No reactivation or new credential/catalog changes once retired; fail closed around races and unresolved work. No automatic deletion or production deployment.
- Accepted work, holds, ciphertext, tombstones and needed keys survive retirement and rollback; tombstones remain indefinitely and at least 90 days from immutable retired_at.
- Every closed error has reason/correlation; TDD RED/GREEN and real PostgreSQL. Do not commit unrelated dirty outbound changes or rewrite migrations.

## Review focus

1. Admission/claim vs retirement both lock orders: `Admission_and_claim_serialize_with_retirement`.
2. Pending/no-subscription work cannot become stranded: `Pending_work_blocks_retirement_and_reviewable_events_remain`.
3. Credential publication/catalog changes cannot race marker: `Publication_and_configuration_are_fenced`.
4. Existing consumer sees unchanged closed disabled object and cannot reactivate retired: `Legacy_consumer_observes_disabled_and_reactivation_is_rejected`.
5. Tombstone and keys remain recoverable after 90 days and unsafe downgrade: `Retired_tombstone_survives_ninety_days_and_downgrade`.

### Task 1: Contract and decision

- [ ] Add explicit ADR and additive OpenAPI POST/GET status schemas, strong If-Match, 409 unresolved work, 412 stale retry and reason/correlation; maintain existing schema enum/shape. Add old/new consumer tests and run RED then GREEN. Run SDK generation/currentness, old/new packaged consumers and actual-base compatibility; record any failure honestly, never hand-edit generated SDKs.

### Task 2: Transactional lifecycle

- [ ] Add a forward migration with immutable retirement timestamp, audit, fail-closed rollback and tenant-safe functions; test authorization, tenant isolation, ETag/retry, preservation, all reactivation/configuration/publication paths and current/unknown credential states with PostgreSQL RED→GREEN. Do not delete or revoke external secrets by assumption.
- [ ] Add deterministic admission/claim, new work insertion and mutation races with barriers, in both orders, and tests blocking pending/leased work while preserving no-subscription reviewable events; assert no stranded accepted work. Verify retention 90+ days via test-only historic fixture and preserve key/ciphertext/holds; no automatic purge.
- [ ] Implement endpoints/store using existing roles and transaction patterns. Test real API, OpenBao/DB errors and no sensitive logging, run role/migration regressions. Commit isolated files after independent review.

### Task 3: CRM interface

- [ ] Add a visible tenant-admin permanent-stop action and clear irreversible confirmation; retrieve the separate retirement status, disable activation/configuration for retired connections and explain pending-work refusal. Use existing i18n/UI/query patterns and generated SDK; no tenant from body.
- [ ] Test successful stop, cancel, missing permission, 409 pending work, 412 refetch, fail-closed controls while status loads or fails/times out, retired disabled controls, stale cross-tenant response and reload; run frontend focused tests and build. No manual generated SDK edits. Update handoff and independently review.

### Task 4: Evidence and handoff

- [ ] Run relevant focused contract and PostgreSQL integration commands, Release solution build, generated SDK check and actual-base compatibility. Review migration/rollback, security and operators' recovery implications; record actual pass/fail/not-run. Update dated handoff and retain independent direct-connection E2E/restore/P0 and user-approved OpenBao operator-policy gates. Do not claim Plan 3 or P0 complete if required evidence remains missing.
