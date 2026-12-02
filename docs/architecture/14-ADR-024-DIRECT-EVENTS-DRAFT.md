# ADR-024 — Direct connection inbound events (draft)

Date: 2026-12-02. Status: proposed, not release approval or evidence that the runtime endpoint exists. This additive contract supports a direct connection independently of a module, publisher manifest or installation. See the [candidate protocol](../superpowers/specs/2026-12-02-direct-inbound-events-design.md) and its [implementation plan](../superpowers/plans/2026-12-02-direct-inbound-events.md).

## Decision

An owner or admin with `integrations.install` maintains immutable, versioned event catalog entries for a connection. The entry pins source, type, schema version, email pointer and data schema. The schema uses JSON Schema draft 2020-12 with bounded size, depth and complexity and no remote references or resolution. Catalog writes require active tenant membership; the tenant never comes from the body.

A sender signs the exact target, security headers and raw body using the connection's inbound HMAC credential. Verify tenant binding and active credential/connection authority independently of body fields; check current authority again at the transaction fence. Persist the event and its subscription snapshot and destination work atomically before returning 202. A matching retry returns its original receipt without scheduling work again; conflicting bytes or version return 409. Admission must not depend on an existing contact and must not create or merge one. A future user-configured workflow resolves or creates a contact and binds the execution to it.

## Coexistence and migration

The existing installation webhook and its credentials, receipts, signing frame and consumers continue unchanged. A sender must explicitly configure a direct connection, provision a new direct credential and update its target and signing implementation. No installation, credential or historical event is implicitly converted. Inventory real consumers and accepted work before considering retirement. Retiring v1 or changing its contract requires a separate decision, migration plan, consumer tests and explicit rollout; this ADR does not authorize that cutover.

Deploy the additive schema and restricted grants before enabling a reviewed endpoint. Disable new ingress before rollback, retain committed inbox/work, tombstones and credential references, and resume only after reconciliation. A destructive downgrade with accepted work must be fenced; do not roll back by discarding accepted events. Actual-base compatibility and the known packaged consumer failure require disposition before release. Security dependency/Semgrep remain FAIL/deferred; production OpenBao waits for the official patch selected by the user. Remote DemoModule E2E and the repository's concurrency, isolation, outage/recovery and restore acceptance gates remain open.
