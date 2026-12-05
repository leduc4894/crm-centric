# Direct connection lifecycle implementation plan

> **For agentic workers:** Use superpowers:executing-plans; one coding agent, RED then GREEN. Keep unrelated dirty files intact.

**Goal:** Let a tenant owner/admin explicitly activate or disable a configured direct connection without a module prerequisite.

**Architecture:** Versioned tenant-scoped transitions lock the connection and use the existing identity, audit and restore boundaries. Activated capability requires a corresponding approved configuration and active credential; disabling fences new use and preserves work. Existing direct credential publication, revocation and test functions must support lifecycle states without relaxing version or restore checks. No event ingress is implied.

**Tech Stack:** .NET 10, PostgreSQL/Testcontainers, OpenAPI 3.1, existing OpenBao credential boundaries and React.

**Spec:** [Direct connection design](../specs/2026-12-01-wave-3-direct-connections-design.md); [ADR-025 candidate](../../architecture/15-ADR-025-DIRECT-CONNECTION-LIFECYCLE-DRAFT.md).

## Constraints

- Strong If-Match, verified owner/admin and `integrations.install`; tenant never from body. Audit each transition atomically. No network inside database transaction. No automatic contact creation.
- Activation must not grant an undefined capability: initially an explicitly configured event catalog entry plus an active inbound key forms an inbound capability; support outbound only after action catalog semantics and corresponding tests exist. Pending credential writes prevent activation. State change increments version, fencing in-flight stale publication. Disabled blocks new work, not credential administration; restore and provider fences remain authoritative.
- `DirectConnection.state` extends a previously closed enum and is breaking for some consumers. The ADR, old/new consumer tests, SDK regeneration and coordinated rollout are required; no production enablement until disposition. Preserve user changes, OpenBao patch gate and deferred security status.

## Tasks

1. Contract-first: verify activate/disable operations, scope, ETag and response status; document closed-enum compatibility and rollback. RED → GREEN contract tests; actual-base compatibility classification and consumer review remain explicit.
2. Real PostgreSQL lifecycle tests: missing/stale ETag, missing capability, foreign tenant, non-admin, activate, disable, audit rollback, concurrent version races, state-guarded downgrade, and pending operation fencing. Test real credential publish/rotate/revoke and probe across active/disabled states with OpenBao before claiming complete.
3. Implement additive migration and checked routines, restricted grants and role validation, API mappings and sanitized errors. Preserve old SQL routines' grants and rollback safety. Adapt credential routines by explicit reviewed forward definitions; never rewrite old migrations or bypass restored-credential fence. Run focused tests and existing direct connection/credential regressions.
4. Update web UI to parse/display all lifecycle states, activate/disable using current ETag, clear state on tenant change and fail closed on stale or ambiguous results. RED → GREEN UI tests, typecheck and lint.
5. Regenerate pinned SDKs, run old/new consumer tests including closed-enum migration, actual-base compatibility and security review. Update handoff with exact evidence, unresolved gates and status. Commit coherent changes only; no deploy/push/full-wave claim.

## Implementation ruling

The earlier inbound-event candidate did not specify a connection ETag for catalog writes. The approved direct-connection design requires optimistic versioning for mutations, so both catalog PUT operations require `If-Match`, atomically advance the connection version with their audit record, and reject writes while active. Re-enable the connection after changing configuration. This ruling affects Plan 3's catalog integration: do not remove the version fence or interpret a changed catalog as automatically enabled during an active revision.
