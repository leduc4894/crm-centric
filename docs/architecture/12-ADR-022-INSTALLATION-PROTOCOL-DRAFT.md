# ADR-022 draft — asynchronous installation and endpoint proof

**Proposed for review, 2026-12-01.** The user selected 1A (durable asynchronous receipt), 3B (same-origin first), signed challenge and operator-managed publisher trust. The details below require approval before editing contracts or enabling installation. The existing [OpenAPI](../contracts/crm-api.openapi.yaml), [callbacks](../contracts/MODULE-CALLBACKS.md) and [webhook v1](../contracts/WEBHOOK-PROTOCOL.md) remain authoritative. See the [decision record](../engineering/20-wave-3-installation-contract-decisions.md).

## Receipt and reads

Proposed cutover is a breaking replacement on the three existing v1 installation create/detail/list operations, behind a coordinated activation gate. This choice needs consumer-owner approval. Existing schema requires manifest metadata in every 202. Synchronous fetching violates the existing durable asynchronous scheduling requirement. A separate version remains an option if consumers cannot cut over together.

Use existing authorization, tenant selector, InstallModule body, limits and cursor parameters. POST additionally requires one Idempotency-Key header (canonical lowercase UUID). Within authenticated tenant, uniquely store key, exact submitted manifestUrl string, installation ID and immutable receipt. In one transaction insert request, catalog placeholder and uniquely keyed discovery work. Return 202 only after confirmed commit, Location equal to the relative existing detail path. Same key and URL always returns the original receipt and Location even after discovery. Different URL returns 409 INSTALL_REQUEST_CONFLICT. Missing/invalid key returns 400 INSTALL_REQUEST_KEY_INVALID. Unknown commit outcome returns 503 INSTALL_REQUEST_UNAVAILABLE, retry same key. Keep mapping for installation lifetime, outstanding work/holds and at least 90 days after terminal discovery failure or uninstall, whichever ends last. After purge key reuse creates a fresh ID. Never reuse installation IDs.

Proposed application/json shapes below are closed objects. Every named field is required. No nulls except where allowed by the referenced current components.

| Representation | Exact fields and constraints |
|---|---|
| Receipt (POST 202, pending detail GET 200) | id (UUID), state (literal discovered) |
| Failure (detail GET 200) | id (UUID), state (literal discovery_failed), reasonToken (current Problem.reasonToken constraints), correlationId (current Problem.correlationId constraints) |
| Materialized detail GET 200 | Current Installation, with state restricted to validated, pending_approval, active, degraded, disabled or uninstalled |
| List GET 200 | Existing InstallationPage with items changed to an array of the above detail union. nextCursor retains existing semantics. |

GET reads the caller's tenant and returns 404 for absent/foreign IDs. Persist failure reason and correlation before completing work. Retry transient fetch failures with bounded attempts (proposal: five within 15 minutes); exhaustion becomes discovery_failed. Permanent policy or signature rejection becomes discovery_failed immediately. Fresh key starts a new request. Historical fully populated discovered rows require inventory and explicit migration classification before activation. Never drop metadata by silently coercing those rows. PATCH/approval on a pre-discovery or failed request returns 409 INSTALLATION_STATE_INVALID; their successful response remains current Installation. Public state stays pending_approval while an approved snapshot awaits proof; approval replay cannot activate.

## Origin gate

Use canonical HTTPS origin (lowercase ASCII IDNA host, effective port, serialized without default 443 or trailing slash). Require manifest URL, sidecar, baseUrl, schema and all discovered operational/navigation targets to share one origin. Reject differing origins with INSTALLATION_ORIGIN_DENIED before contacting them. Reject redirects in discovery and challenge. Apply current URL, DNS pinning, TLS, bounded response and operator private-network policy on each fetch. Store the approved origin with snapshot bytes/hash. No tenant exception in this first flow. Cross-origin support specified by callback v1 needs an explicit acceptance deferral or later versioned approval endpoint. Demo manifest targets share its base origin; real deployment additionally needs a manifest served there and a reachable challenge endpoint.

## Endpoint challenge v1 proposal

POST to the snapshot origin at fixed path /.well-known/crm-installation-challenge/v1 (origin-rooted even when baseUrl has a path). JSON UTF-8 without BOM, application/json, max 4 KiB request and response, no compression, redirects or credentials in URLs. Timeout 5 seconds. Reject duplicate/unknown/missing fields. Request fields in framing order follow. All are JSON strings except issuedAt/expiresAt, which are nonnegative integer Unix seconds written as canonical decimal. Version is implicit in the fixed path and domain line.

| Field | Binding |
|---|---|
| tenantId, installationId, challengeId | Three canonical lowercase UUIDs from persisted challenge |
| source | Exact /modules/{moduleId}/installations/{installationId} from approved snapshot |
| keyId | Webhook v1 key ID grammar, scoped to this installation's pending credential |
| origin | Exact canonical approved origin |
| manifestHash | SHA-256 of exact snapshot bytes, 64 lowercase hex |
| nonce | Fresh random 32 bytes, 64 lowercase hex |
| issuedAt, expiresAt | expiresAt = issuedAt + 300 |

Receiver matches locally provisioned tenant/installation/key, expected origin, source and snapshot hash before signing, and requires issuedAt <= now < expiresAt. Use raw pending HMAC key bytes, separately provisioned through an authenticated operator channel before challenge. No bootstrap secret travels in this exchange. Return 200 with exactly challengeId and proof strings. Proof is lowercase hex HMAC-SHA256 over ASCII domain line crm-install-proof-v1 followed by the ten field values above in order, one per line. Terminate **every** line, including expiry, with a single LF. No spaces, CR, JSON quoting or BOM. Exact expected field validation excludes control characters. Webhook verification retains its separate domain.

Public known-answer vector uses synthetic key bytes 0 through 31 inclusive. Field values below use repetition notation only for display. Expand each repeated byte pair before framing.

~~~text
tenantId         00000000-0000-4000-8000-000000000001
installationId   00000000-0000-4000-8000-000000000002
challengeId      00000000-0000-4000-8000-000000000003
source           /modules/demo.module/installations/00000000-0000-4000-8000-000000000002
keyId            demo-key
origin           https://demo.example.net
manifestHash     "00" repeated 32 times
nonce            "11" repeated 32 times
issuedAt         1700000000
expiresAt        1700000300
proof            69f059a56f1cffe90f5523869bff676a18be012cd13c0fe5157443989d983c63
~~~

At now=1700000299 this vector passes the time check; at 1700000300 it expires. Removing final LF must fail proof validation. Receiver can repeat identical proof for identical retry within TTL. CRM retries timeouts/429/5xx with same persisted challenge until expiry; other unsuccessful statuses or malformed proof stop the attempt. Receiver errors use Problem with safe correlationId and 400 CHALLENGE_INVALID, 401 CHALLENGE_BINDING_INVALID or 401 CHALLENGE_EXPIRED. On CRM, reload persisted challenge, verify bound fields and constant-time proof, then atomically consume once with activation, checking current time, trust, approval revision, grants, pending key and lifecycle. Stale revision/revoked key invalidates proof; a consumed challenge cannot activate twice. Duplicate worker completion observes recorded success without repeating effects. After expiry issue a new ID/nonce only for a still-authorized operation. During rotation challenge the replacement key only; keep prior webhook overlap under current v1 rules, terminate overlap immediately on compromise. Record safe reason/correlation only.

## Operator authority and lifecycle

Operator-only administration writes an audited trust anchor keyed by moduleId/keyId with Ed25519 public bytes, immutable fingerprint, canonical allowed origins, status and monotonically increasing revision. Retire IDs permanently; rotate using a new ID. Preserve rows on revoke. No tenant or module caller may mutate anchors. Reverify exact persisted manifest bytes, sidecar, source provenance and origin against the active anchor. Keep cryptographic work outside network calls; never hold a transaction across remote calls.

Approval and activation lock the matching trust row FOR UPDATE before the installation row, reread revision/status/origins, check immutable snapshot and credential operation under those locks and commit approval/activation and audit together. An outside-transaction signature check is reusable only when the locked anchor revision, fingerprint and exact snapshot/provenance match the verification inputs. Revoke takes the same trust lock and commits disabled trust and audit. All eligibility checks require live anchor status/revision, including before claim/send, ingest acceptance, panel reads/cache and credential use. Pin eligibility to the approved revision; changes require reapproval. If revoke wins, approval fails. If approval wins, subsequent operations are fenced as soon as revoke commits. Work already sent may finish; retain outcomes, never automatically redispatch. Reconciliation disables affected installations, invalidates challenges, revokes secret bindings and invalidates cache idempotently with audited durable work enqueued in the revoke transaction. Re-enable requires active trust, fresh approval, credentials and proof. Uninstall preserves tombstones/history. Historical records missing evidence remain fenced.

## Consumer migration and rollback gates

1. Inventory API callers, generated clients, dashboards, external modules, historical rows and deployed endpoint status. Capture actual-base OpenAPI diff and old consumer binary/fixture against baseline. Old strict consumer accepts full Installation and rejects receipt, failed detail and mixed list. Test old request without Idempotency-Key against candidate (400). Record real owners and supported cutover window; unknown owners block replacement.
2. Produce candidate schemas and executable old/new consumer tests before rollout. New consumer accepts original full rows and pending/failed/materialized candidate reads, preserves cursor, retries POST using original key/URL, handles 503/409 and forbids cross-tenant visibility. Assert status/header/body contracts, concurrent dedup and rollback round trips. Dual-read client can ship before server, with feature-gated header/send and explicit handling of full legacy POST response. Resolve historical discovered rows and legacy server acceptance of new headers in staging.
3. Independently implement receiver and CRM vector tests, vary each signed field, final LF, key rotation, source, expiry, replay, wrong tenant, origin and snapshot change. Exercise real PostgreSQL concurrent approve/revoke and consume/disable orderings, restart after unknown commit, duplicate worker completion and stale cache reads. Verify same-origin Demo E2E and negative cross-origin case with actual network policy.
4. Expand storage additively, deploy clients/receiver and fenced server first. Enable only for coordinated cohort after ADR, actual-base security review, tested consumer migration, acceptance-owner signoff and restore rehearsal. Rollback fences create, workers, approvals, activations and new sends, drains or records in-flight work, retains receipts/keys/audit and keeps a compatible read surface for already-issued Locations. Resume only with compatible handlers. Never run a downgrade that reopens approval or drops pending work. Confirm staged rollback with both clients before release.
5. Open decisions include contract-owner approval of v1 replacement, operator secure provisioning and administration mechanism, historical migration evidence, retention/timeout budgets and acceptance disposition for cross-origin. No public implementation, remote E2E, recovery/restore or P0 exit is established by this proposal.
