# Wave 3 connection and event boundaries

**Proposal 0.1 · 2026-12-01 · decisions OPEN.** Scope is independent systems exchanging typed events and actions through CRM APIs. The public v1 contracts and P0 acceptance remain authoritative. Wave 3 prepares delivery and operator recovery. Wave 4 owns rule editing, evaluation, execution snapshots and trigger-to-action integration. Wave 5 owns crash/restore drills. Security FAIL/deferred and P0 OPEN.

## Connection and catalog decisions

Assume separate processes, deployments, credentials and databases, no shared internal assemblies or scripts. A CRM contact, an external entity and an OIDC identity have different lifecycles. The catalog describes a versioned capability and its entity type, input/output schema hashes, endpoints and required scopes. A tenant connection selects an approved immutable revision and grants. Queued work retains that revision across upgrades.

| Option | Operation and trade-off | Compatibility and decision |
|---|---|---|
| A. Installation-backed connection | Present one connection per existing installation and read its manifest snapshot as the catalog. Reuse verified source, grants, approval and disabled state. Systems must implement the v1 handshake or use a separately deployed conforming adapter. | Recommended for initial review. No new wire identifier, namespace or credential format. Plan 2 product/security decision OPEN. |
| B. Parallel catalog | Introduce separately versioned provisioning for operators to register integrations without module manifests. Keep native modules on v1. Requires independent publisher/endpoint governance, revocation, coexistence and a stable mapping of connection namespaces. | OPEN. Separate ingress/adapter contract where behavior differs. Never interpret a v1 installation header as a new namespace or migrate existing keys implicitly. |

Separate decisions remain OPEN for publisher trust/registry changes (product/security, Plan 2), panel/SSO scope and replacement of the independent remote DemoModule (product/acceptance owners, Plan 6). Existing Ed25519 publisher verification, pinned descriptors, challenge, approved grants, schema-only panels, separate OIDC clients with PKCE, module authorization and full Demo E2E remain required. Trading/LMS simulations add coverage. A replacement needs explicit acceptance revision, applicable ADR, migration and consumer proof. No wire diff proposed here. Plan 3–5 owners must review any new transport, receiver capability or identity namespace before implementing it. [Reconciliation and RT owners](../../engineering/18-wave-3-contract-acceptance-reconciliation.md)

## Provisioning and trust

Operator manages publisher keys and allowed origins. Tenant administrator approves the installation snapshot and least grants after validation. Verify signature over exact manifest bytes, increasing release version, descriptor uniqueness, scopes and pinned SHA-256 of schema bytes; validate local snapshots only, rejecting unbounded or remote references. Challenge binds the exact source. Issue inbound HMAC key out of band (at least 32 random bytes), index installation/key ID to status, source, scope and secret reference. Check authentication before tenant data access. Outbound OAuth client credentials are audience-, installation-, tenant- and scope-bound; use separate secret references and service tokens. Rotate outbound credentials via the issuer, invalidate cached tokens on revoke and recheck grants before send. Issuance UI, secret-store provider and issuer-specific revocation latency remain OPEN. Audit grants, provisioning, rotation and revoke using actor and reference IDs only.

Apply HTTPS, size/time bounds and origin checks to every manifest, sidecar, schema, health, navigation, panel and action target. Validate DNS addresses at connect and delivery, bind the connection to an approved address with TLS host verification, reject rebinding and forbidden destinations. Disable redirects for actions; otherwise disable or validate every hop. Cross-origin requires explicit egress approval. Only an operator-managed allowlist can authorize private networks; tenant configuration cannot open loopback, metadata or link-local access. [Module callbacks and publisher policy](../../contracts/MODULE-CALLBACKS.md)

## Ingress and recovery

TLS POST to exact queryless `/api/v1/integrations/events`, content type `application/cloudevents+json`, identity/no encoding, UTF-8 without BOM, at most 256 KiB enforced before buffering/parsing. Require exactly one canonical lowercase UUID X-Installation-Id, X-Webhook-Key-Id (1–64 alphanumeric, underscore or hyphen), X-Event-Id (1–128 alphanumeric or dot, underscore, colon, hyphen), X-Event-Timestamp (decimal Unix seconds, no leading zero) and X-Event-Signature (v1= plus 64 lowercase hex). Reject folded, padded, duplicate or CR/LF-bearing headers. HMAC-SHA256 signs UTF-8 lines `crm-webhook-v1`, `POST`, fixed path, installation ID, key ID, timestamp and event ID in order, **each terminated by LF**, followed by unchanged raw body bytes. Compare digest in constant time. Accept clock difference ≤300 seconds in either direction. Verify signature before parsing. Unknown bindings share the auth failure; only authenticated active/degraded installations with publish grants proceed.

Require specversion 1.0, id identical to header, registered versioned type, exact handshake source `/modules/{moduleId}/installations/{installationId}`, time (business occurrence), datacontenttype application/json, nonempty subject and object data matching the pinned schema. Optional dataschema cannot trigger network resolution. Demo data.externalEntityId equals subject. Extensions cannot grant scopes, choose contacts or select tenant. [Envelope](../../contracts/cloud-event.schema.json) · [Webhook v1](../../contracts/WEBHOOK-PROTOCOL.md)

Within a tenant transaction insert inbox plus work, using DB uniqueness on (tenant, installation, source, event ID). Resolve a concurrent collision against the committed row. Equal raw SHA-256 returns its inbox UUID with duplicate status, different bytes yield conflict without new work. ACK only after confirmed commit: 202 with id, status (accepted/pending or duplicate) and correlationId. An uncertain commit yields 503 if a response is possible. If the response is lost after commit, retry the same bytes and identity; DB state decides the result. Unmatched work remains accepted.

| HTTP | Existing reason tokens |
|---|---|
| 400 | WEBHOOK_HEADER_INVALID, EVENT_SCHEMA_INVALID, EVENT_HEADER_ID_MISMATCH, EVENT_SOURCE_INVALID, EVENT_SUBJECT_MISMATCH |
| 401 / 403 | WEBHOOK_AUTH_INVALID, WEBHOOK_TIMESTAMP_INVALID / INSTALLATION_INACTIVE, EVENT_SCOPE_DENIED |
| 409 / 413 / 415 | EVENT_ID_CONFLICT / PAYLOAD_TOO_LARGE / CONTENT_TYPE_UNSUPPORTED |
| 429 / 503 | RATE_LIMITED / INGEST_UNAVAILABLE |

Errors use Problem Details with validated/generated correlationId. Persist sender raw bytes until checkpoint; retry timeout/429/5xx with capped jitter and Retry-After, fresh delivery timestamp and active key. Stop on 400/409/413/415, remediate 401, respect revoke on 403. Rotation uses new key ID with default 24h overlap; explicit compromise revoke takes effect immediately. Keep payload while work is open, in DLQ or under hold. Default payload retention 30 days after terminal resolution and closure of replay/holds. Keep identity/hash/inbox UUID tombstone throughout installation and outstanding replay/outbox, then 90 days after uninstall subject to retention policy. Never reuse installation ID. Purged terminal payload yields EVENT_PAYLOAD_EXPIRED on replay. Protect potentially identifying sources and subjects.

## Contact resolution and projection

Under option A, (tenant, connection, descriptor entityType, subject) is exactly the installation-scoped external-link key. Enforce one active contact per key and one active external ID per contact/installation/entity type. Authorized tenant operator links/unlinks explicitly after checking both objects in the same tenant. No automatic email match or identity-user linkage. Worker rechecks tenant, installation, contact, current link and snapshot in transaction; unknown/ambiguous/replaced/revoked link enters review. Serialize link changes with resolution or use conditional writes and retry. Capture immutable source, type, occurrence time, inbox ID, installation and mapping provenance. Unique (tenant, contact, inbox, entry kind) prevents duplicate timeline entries; order by occurrence time and ID descending. Preserve original contact history across relink; operator review governs replay against the original snapshot.

For contact mutations validate strong If-Match, require tenant/id/version predicate; missing 428, stale 412, malformed 400. Check version before deciding no-op. Real change advances version with audit/outbox atomically; unchanged tag/data leaves version and mutation audit/outbox unchanged. A projection racing a contact change must re-read/revalidate before making a change. [State and concurrency](../../architecture/07-P0-ACCESS-AND-STATE.md)

## Action delivery and lifecycle

Persist action UUID and immutable destination installation, typed destination link, descriptor/schema revision, request bytes/hash and correlation with originating work in one transaction. For a rule step enforce unique (tenant, execution, step); Wave 4 owns creation from a real execution. Claim with an expiring lease, commit, validate current status/grants/rule/link at claim and immediately before dispatch, perform network I/O outside transaction. Fence result/lease updates by claim generation. Receiver v1 authenticates service binding, validates matching Idempotency-Key/actionRunId UUID, actionId, contactRef ownership and pinned input. It commits effect, request hash and result keyed by installation/key atomically before HTTP 200. Equal retry returns stored result; conflict 409 ACTION_ID_CONFLICT. Validate response actionRunId/output schema; no 202 success. Bounds 256 KiB each direction, 10s timeout, no redirects.

For v1, retry timeout/429/5xx with identical bytes/key, full jitter from 1s capped at 15min, maximum 12 attempts or 24h, whichever first. 400/404/409/422 terminal, 401/403 require credentials/grants remediation. Unknown or invalid success response cannot mark success; reconcile against durable receiver record, retaining identity. Persist pending/succeeded/retryable_failed/terminal_failed/skipped, attempts, safe reasons and DLQ/review state. Receiver retains dedup/result through uninstall and closure of every replay window. For a non-v1 receiver without durable dedup, proposed policy is to block automatic repeat after ambiguous send and require operator reconciliation with independent evidence of effect before deciding disposition. Capability declaration, reconciliation interface and eligibility to dispatch remain OPEN (Plan 5); never advertise such a receiver as v1.

Disable/revoke stops new ingress, claim and send; invalidate panel/credential caches, skip unsent work with INSTALLATION_INACTIVE and index it for review. Record already-in-flight result without dispatching successors. Uninstall revokes credentials and tombstones state/history. Reactivation requires fresh credential/challenge. Explicit replay retains original IDs, revision, link, bytes and destination; recheck grants, rule and installation, reject inactive rule or revoked link with REPLAY_RULE_INACTIVE/LINK_REVOKED. [Callback](../../contracts/MODULE-CALLBACKS.md)

Measure ACK latency, duplicate/conflict counts, pending age, processing lag, retry/DLQ, lease expiry, clock skew, unmatched and blocked counts separately. Correlate sanitized server IDs across inbox/action/replay and transactional audits of actor/grants/changes. Redact credentials, tokens, signatures, payloads and external personal identifiers; pre-auth telemetry has no asserted tenant.

## Deployment and rollback proposal

Expand schema additively, keep old readers, populate aliases from verified existing installations, quarantine missing/ambiguous bindings. Compare per-tenant counts, stable IDs, hashes, grants and unfinished work before enabling new writes per tenant. Retain original namespace, pins, payloads, secrets references, tombstones and receiver dedup. On rollback stop new claims, record in-flight attempts, route compatible writes to old handlers, retain and drain incompatible accepted work with a compatible worker or hold for explicit recovery. Never restore an earlier DB snapshot over newly accepted events as a deployment rollback. Resume after reconciling sender checkpoints, inbox, projections and remote outcomes; test forward/rollback from prior fixtures with outstanding work. OPEN for concrete migration until model and consumer decision.

## Planned verification — no runtime evidence yet

PG denotes real PostgreSQL/Testcontainers. Each row names evidence to collect; targeted security tests run in the owning plan.

| Proposed test | Input and assertion | Level / owner | Evidence |
|---|---|---|---|
| ClockAndBytes | ±300 accepted, ±301 rejected; known-answer UTF-8 passes, altered bytes/signature fail | verifier P3 | fixture result + HTTP statuses |
| FramingLimits | duplicate each security header, padded values, invalid UTF-8/BOM, encoding; valid signed 256 KiB vs +1 byte | HTTP P3 | rejects, exact boundary ACK, zero rejected rows |
| BindingIsolation | wrong key/installation, wrong source, header/body ID or Demo subject mismatch, signed A payload claiming B, insufficient grant | HTTP/PG P2–3 | reason/correlation and absence of B reads/writes |
| RotationAndRevoke | old/new overlap, expiry, compromise and disabled binding | integration P2–3 | decisions before/after clock/revoke |
| ScopedDuplicates | 100 concurrent identical deliveries, one conflicting hash, same ID across two installations | fixture + parallel PG P3–5 | 202 same UUID, 409, two scoped inbox IDs, one logical downstream row per event |
| CommitAndAck | fault before commit, ambiguous commit, drop ACK after commit; identical retry | PG + HTTP P3 | no premature 202, inbox/work both or neither, eventual same ID |
| OfflineReplay | disconnect 30 minutes; reconnect durable sender, sign anew, unchanged bytes | independent systems P6 | checkpoints, lag and counts after drain |
| LinkRace | missing/ambiguous subject, concurrent relink, A/B contact, stale ETag, valid no-op | PG P4 | review entry, stable provenance, correct version/audit counts |
| EndpointPolicy | DNS target changes after approval or redirect to forbidden host | controlled DNS/HTTP P2/P5 | zero forbidden connections, redacted reason |
| AmbiguousAction | two workers, receiver commits then times out; receiver without dedup | PG + independent receiver P5/P6 | stable key/bytes, one v1 effect/result, unsafe repeat blocked |
| DisableAndReplay | revoke during claim/send, changed rule/link, retry exhaustion | PG/HTTP P2/P5 | skipped vs in-flight history, bounded DLQ, authorized explicit replay only |
| RetentionAndRollback | prune open work, uninstall with outstanding replay, rollback with accepted work | PG P3–5 | retained recoverable bytes/IDs, expired terminal reason, reconciled counts |
| CrashAndRestore | kill at send/ACK boundaries; isolated backup + WAL restore and remote reconciliation | process/DR Wave 5 | measured RPO ≤15 min/RTO ≤4 h, retained identities, no duplicate effect |

Plan 7 collects focused results, full suite and CI. Independent DemoModule E2E, tenant isolation, concurrency, outage recovery and restore remain OPEN. [Acceptance matrix](../../engineering/03-ACCEPTANCE-MATRIX.md)
